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
            };
            incident.Resources.Add(new IncidentResource
            {
                ResourceId = f.ResourceId, Label = f.ResourceLabel, FirstFailedAt = f.FirstFailedAt, LastFailedAt = f.At, LastObserved = f.Observed,
            });
            incident.Events.Add(new IncidentEvent { At = f.FirstFailedAt, Type = "first-failure", Detail = $"{f.ResourceLabel}: {f.Observed}" });
            incident.Events.Add(new IncidentEvent { At = f.At, Type = "opened", Detail = $"{f.ConsecutiveFailures} consecutive failed checks" });
            db.Incidents.Add(incident);
            await db.SaveChangesAsync(ct); // assigns the incident number
            Notify(db, incident, "opened", urgent: incident.Severity == IncidentSeverity.Urgent,
                $"{incident.Code} opened: {incident.Title}", $"{f.ResourceLabel} — observed {f.Observed}, expected {f.Expected}.");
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
                Notify(db, incident, "resolved", urgent: false, $"{incident.Code} recovered: {incident.Title}",
                    $"Recovered after {Describe(at - incident.OpenedAt)}.");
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
        return true;
    }

    private void Notify(AppDbContext db, Incident incident, string transition, bool urgent, string title, string body)
    {
        foreach (var (channel, destination) in routing.DestinationsFor(incident.ProjectId, urgent))
        {
            db.Outbox.Add(new OutboxMessage
            {
                DedupKey = $"incident:{incident.Id}:{transition}:{channel}:{destination}",
                Channel = channel,
                Destination = destination,
                ProjectId = incident.ProjectId,
                IncidentId = incident.Id,
                Urgent = urgent,
                Title = title,
                Body = body,
                Link = $"/incidents/{incident.Number}",
                CreatedAt = clock.GetUtcNow(),
                NextAttemptAt = clock.GetUtcNow(),
            });
        }
    }

    private static string Describe(TimeSpan t) =>
        t.TotalMinutes < 1 ? $"{t.TotalSeconds:0} s" : t.TotalHours < 1 ? $"{t.TotalMinutes:0} min" : $"{t.TotalHours:0.#} h";
}
