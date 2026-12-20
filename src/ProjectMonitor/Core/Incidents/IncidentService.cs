using Microsoft.EntityFrameworkCore;
using ProjectMonitor.Core.Data;
using ProjectMonitor.Core.Notifications;

namespace ProjectMonitor.Core.Incidents;

public sealed record FailureSignal(
    Guid ProjectId,
    string Module,
    string CauseKey,
    string Title,
    Guid ResourceId,
    string ResourceLabel,
    string Observed,
    string Expected,
    DateTimeOffset At,
    DateTimeOffset? LastSuccessAt,
    DateTimeOffset FirstFailedAt,
    int ConsecutiveFailures);

/// <summary>
/// Incident lifecycle: open (deduplicated by project + cause), group affected resources, acknowledge,
/// recover. All changes and their notifications are written through the caller's DbContext so they
/// commit in one transaction with the observation that caused them.
/// </summary>
public sealed class IncidentService(NotificationRouting routing, TimeProvider clock)
{
    public async Task<Incident> RecordFailureAsync(AppDbContext db, FailureSignal f, CancellationToken ct)
    {
        var incident = await db.Incidents.Include(i => i.Resources)
            .FirstOrDefaultAsync(i => i.ProjectId == f.ProjectId && i.CauseKey == f.CauseKey && i.Status != IncidentStatus.Resolved, ct);

        if (incident is null)
        {
            incident = new Incident
            {
                ProjectId = f.ProjectId,
                Module = f.Module,
                CauseKey = f.CauseKey,
                Title = f.Title,
                Observed = f.Observed,
                Expected = f.Expected,
                FailureCount = f.ConsecutiveFailures,
                OpenedAt = f.At,
                LastFailureAt = f.At,
                LastSuccessBeforeAt = f.LastSuccessAt,
                LastAlertAt = f.At,
            };
            incident.Resources.Add(new IncidentResource
            {
                ResourceId = f.ResourceId, Label = f.ResourceLabel, FirstFailedAt = f.FirstFailedAt, LastFailedAt = f.At, LastObserved = f.Observed,
            });
            incident.Events.Add(new IncidentEvent { At = f.FirstFailedAt, Type = "first-failure", Detail = $"{f.ResourceLabel}: {f.Observed}" });
            incident.Events.Add(new IncidentEvent { At = f.At, Type = "opened", Detail = $"{f.ConsecutiveFailures} consecutive failed checks" });
            db.Incidents.Add(incident);
            await db.SaveChangesAsync(ct); // assigns the incident number
            await NotifyAsync(db, incident, "opened", "opened", urgent: incident.Severity == IncidentSeverity.Urgent,
                $"{incident.Code} opened: {incident.Title}", $"{f.ResourceLabel} — observed {f.Observed}, expected {f.Expected}.", ct);
            return incident;
        }

        // Repeat failure: update the open incident, never alert again.
        incident.FailureCount++;
        incident.LastFailureAt = f.At;
        incident.Observed = f.Observed;
        var resource = incident.Resources.FirstOrDefault(r => r.ResourceId == f.ResourceId);
        if (resource is null)
        {
            incident.Resources.Add(new IncidentResource
            {
                IncidentId = incident.Id, ResourceId = f.ResourceId, Label = f.ResourceLabel,
                FirstFailedAt = f.FirstFailedAt, LastFailedAt = f.At, LastObserved = f.Observed,
            });
            db.IncidentEvents.Add(new IncidentEvent { IncidentId = incident.Id, At = f.At, Type = "resource-added", Detail = f.ResourceLabel });
        }
        else
        {
            if (resource.RecoveredAt is not null)
                db.IncidentEvents.Add(new IncidentEvent { IncidentId = incident.Id, At = f.At, Type = "resource-failed-again", Detail = f.ResourceLabel });
            resource.LastFailedAt = f.At;
            resource.RecoveredAt = null;
            resource.LastObserved = f.Observed;
        }
        return incident;
    }

    /// <summary>Marks the resource recovered in every open incident; resolves incidents whose resources all recovered.</summary>
    public async Task RecordRecoveryAsync(AppDbContext db, Guid projectId, Guid resourceId, DateTimeOffset at, CancellationToken ct)
    {
        var open = await db.Incidents.Include(i => i.Resources)
            .Where(i => i.ProjectId == projectId && i.Status != IncidentStatus.Resolved
                        && i.Resources.Any(r => r.ResourceId == resourceId && r.RecoveredAt == null))
            .ToListAsync(ct);

        foreach (var incident in open)
        {
            var resource = incident.Resources.First(r => r.ResourceId == resourceId);
            resource.RecoveredAt = at;
            if (incident.Resources.All(r => r.RecoveredAt is not null))
            {
                incident.Status = IncidentStatus.Resolved;
                incident.ResolvedAt = at;
                db.IncidentEvents.Add(new IncidentEvent { IncidentId = incident.Id, At = at, Type = "recovered", Detail = "All affected resources recovered" });
                incident.MutedUntil = null;
                await NotifyAsync(db, incident, "resolved", "resolved", urgent: false, $"{incident.Code} recovered: {incident.Title}",
                    $"Recovered after {Describe(at - incident.OpenedAt)}.", ct);
            }
            else
            {
                db.IncidentEvents.Add(new IncidentEvent { IncidentId = incident.Id, At = at, Type = "resource-recovered", Detail = resource.Label });
            }
        }
    }

    /// <summary>Acknowledging keeps monitoring and recovery detection running.</summary>
    public async Task<bool> AcknowledgeAsync(AppDbContext db, Guid incidentId, string actor, string channel, CancellationToken ct)
    {
        var incident = await db.Incidents.FirstOrDefaultAsync(i => i.Id == incidentId, ct);
        if (incident is null || incident.Status != IncidentStatus.Open) return false;
        var now = clock.GetUtcNow();
        incident.Status = IncidentStatus.Acknowledged;
        incident.AcknowledgedAt = now;
        incident.AcknowledgedBy = actor;
        db.IncidentEvents.Add(new IncidentEvent { IncidentId = incident.Id, At = now, Type = "acknowledged", Actor = actor, Channel = channel });
        await NotifyAsync(db, incident, "acknowledged", "acknowledged", urgent: false,
            $"{incident.Code} acknowledged by {actor}", $"{incident.Title}. Checks keep running; reminders stop.", ct);
        return true;
    }

    /// <summary>"Mute 1h": suppresses reminders for the incident until the given time. Checks and recovery detection continue.</summary>
    public async Task<bool> MuteAsync(AppDbContext db, Guid incidentId, string actor, string channel, TimeSpan duration, CancellationToken ct)
    {
        var incident = await db.Incidents.FirstOrDefaultAsync(i => i.Id == incidentId, ct);
        if (incident is null || incident.Status == IncidentStatus.Resolved) return false;
        var now = clock.GetUtcNow();
        incident.MutedUntil = now + duration;
        incident.MutedBy = actor;
        db.IncidentEvents.Add(new IncidentEvent
        {
            IncidentId = incident.Id, At = now, Type = "muted", Actor = actor, Channel = channel,
            Detail = $"until {incident.MutedUntil.Value.UtcDateTime:HH:mm} UTC",
        });
        // Each mute is its own event (two mutes may land in the same second), so it gets its own id.
        await NotifyAsync(db, incident, "muted", $"muted:{Guid.CreateVersion7():N}", urgent: false,
            $"{incident.Code} muted by {actor}", $"Reminders paused until {incident.MutedUntil.Value.UtcDateTime:HH:mm} UTC.", ct);
        return true;
    }

    /// <summary>
    /// Queues a reminder for every open, unacknowledged, unmuted urgent incident whose last alert is older than
    /// the project's repeat interval. Called by the worker's delivery loop; saves its own changes.
    /// </summary>
    public async Task<int> EnqueueRemindersAsync(AppDbContext db, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var candidates = await (from i in db.Incidents
                                join p in db.Projects on i.ProjectId equals p.Id
                                where i.Status == IncidentStatus.Open && i.Severity == IncidentSeverity.Urgent
                                      && i.LastAlertAt != null && (i.MutedUntil == null || i.MutedUntil <= now)
                                      && p.Incidents.RepeatAlertMinutes > 0 && !p.IsDemo
                                select new { Incident = i, p.Incidents.RepeatAlertMinutes }).ToListAsync(ct);
        var queued = 0;
        foreach (var c in candidates.Where(c => c.Incident.LastAlertAt!.Value.AddMinutes(c.RepeatAlertMinutes) <= now))
        {
            var incident = c.Incident;
            incident.ReminderCount++;
            incident.LastAlertAt = now;
            incident.MutedUntil = null;
            db.IncidentEvents.Add(new IncidentEvent { IncidentId = incident.Id, At = now, Type = "reminder", Detail = $"reminder {incident.ReminderCount}" });
            await NotifyAsync(db, incident, "reminder", $"reminder:{incident.ReminderCount}", urgent: true,
                $"{incident.Code} still failing: {incident.Title}",
                $"Open for {Describe(now - incident.OpenedAt)}, {incident.FailureCount} failed checks. Acknowledge to stop reminders.", ct);
            queued++;
        }
        if (queued > 0) await db.SaveChangesAsync(ct);
        return queued;
    }

    private async Task NotifyAsync(AppDbContext db, Incident incident, string kind, string dedupPart, bool urgent, string title, string body, CancellationToken ct)
    {
        var slug = await db.Projects.Where(p => p.Id == incident.ProjectId).Select(p => p.Slug).FirstAsync(ct);
        var now = clock.GetUtcNow();
        foreach (var (channel, destination) in await routing.DestinationsAsync(db, incident.ProjectId, kind, ct))
        {
            db.Outbox.Add(new OutboxMessage
            {
                DedupKey = $"incident:{incident.Id}:{dedupPart}:{channel}:{destination}",
                Channel = channel,
                Destination = destination,
                ProjectId = incident.ProjectId,
                IncidentId = incident.Id,
                Kind = kind,
                Urgent = urgent,
                Title = title,
                Body = body,
                Link = $"/p/{slug}/incidents/{incident.Number}",
                CreatedAt = now,
                NextAttemptAt = now,
            });
        }
    }

    private static string Describe(TimeSpan t) =>
        t.TotalMinutes < 1 ? $"{t.TotalSeconds:0} s" : t.TotalHours < 1 ? $"{t.TotalMinutes:0} min" : $"{t.TotalHours:0.#} h";
}
