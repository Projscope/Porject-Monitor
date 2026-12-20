using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ProjectMonitor.Core.Data;
using ProjectMonitor.Core.Incidents;
using ProjectMonitor.Core.Notifications;
using ProjectMonitor.Core.Security;
using ProjectMonitor.Pages.Settings;
using ProjectMonitor.Web;

namespace ProjectMonitor.Pages.Project;

/// <summary>Integrations: where this project's alerts go (routes per channel), reminders, and future data connectors.</summary>
public sealed class IntegrationsModel(ProjectContext ctx, IncidentQuery incidents, AppDbContext db, ProjectAccess access,
    ChannelConfig config, NotificationRouting routing, AuditLog audit, TimeProvider clock) : ProjectPageModel(ctx, incidents)
{
    public List<NotificationRoute> Routes { get; private set; } = [];
    public HashSet<string> Configured { get; private set; } = [];
    public Dictionary<Guid, (DateTimeOffset? SentAt, string? Error)> LastDelivery { get; private set; } = [];
    public bool IsAdmin { get; private set; }
    [TempData] public string? Flash { get; set; }
    [TempData] public string? Error { get; set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (!await LoadAsync("integrations", ct)) return NotFound();
        IsAdmin = await access.IsAdministratorAsync(User);
        Routes = await db.Set<NotificationRoute>().AsNoTracking().Where(r => r.ProjectId == Project.Id).OrderBy(r => r.CreatedAt).ToListAsync(ct);
        Configured = (await config.AllAsync(ct)).Where(c => c.Enabled).Select(c => c.Channel).ToHashSet();
        foreach (var r in Routes)
        {
            var dest = r.Channel == Channels.WebPush ? null : r.Destination;
            var last = await db.Outbox.AsNoTracking()
                .Where(o => o.ProjectId == Project.Id && o.Channel == r.Channel && (dest == null || o.Destination == dest))
                .OrderByDescending(o => o.Id).Select(o => new { o.SentAt, o.LastError }).FirstOrDefaultAsync(ct);
            if (last is not null) LastDelivery[r.Id] = (last.SentAt, last.LastError);
        }
        return Page();
    }

    private async Task<bool> CanEditAsync(CancellationToken ct) => await LoadAsync("integrations", ct, track: true) && await access.IsAdministratorAsync(User);

    public async Task<IActionResult> OnPostAddRouteAsync(string channel, string? destination, string? label, CancellationToken ct)
    {
        if (!await CanEditAsync(ct)) return NotFound();
        var (ok, dest, error) = RouteInput.Validate(channel, destination);
        if (!ok) return Back(error: error);
        if (await db.Set<NotificationRoute>().AnyAsync(r => r.ProjectId == Project.Id && r.Channel == channel && r.Destination == dest, ct))
            return Back(error: "That destination is already routed.");
        db.Add(new NotificationRoute
        {
            ProjectId = Project.Id, Channel = channel, Destination = dest, Urgent = true,
            Label = label?.Trim() is { Length: > 0 } l ? l[..Math.Min(l.Length, 200)] : null, CreatedAt = clock.GetUtcNow(),
        });
        audit.Add(db, "route.add", "ok", Actor, projectId: Project.Id, detail: $"{channel} {dest}");
        await db.SaveChangesAsync(ct);
        return Back($"{Channels.Label(channel)} added. Use “Send test” to check it.");
    }

    public async Task<IActionResult> OnPostToggleAsync(Guid id, string field, CancellationToken ct)
    {
        if (!await CanEditAsync(ct)) return NotFound();
        var route = await db.Set<NotificationRoute>().FirstOrDefaultAsync(r => r.Id == id && r.ProjectId == Project.Id, ct);
        if (route is null) return NotFound();
        if (field == "urgent") route.Urgent = !route.Urgent; else if (field == "digest") route.Digest = !route.Digest; else return BadRequest();
        audit.Add(db, "route.update", "ok", Actor, projectId: Project.Id, detail: $"{route.Channel} {route.Destination} urgent={route.Urgent} digest={route.Digest}");
        await db.SaveChangesAsync(ct);
        return Back();
    }

    public async Task<IActionResult> OnPostRemoveRouteAsync(Guid id, CancellationToken ct)
    {
        if (!await CanEditAsync(ct)) return NotFound();
        await db.Set<NotificationRoute>().Where(r => r.Id == id && r.ProjectId == Project.Id).ExecuteDeleteAsync(ct);
        audit.Add(db, "route.remove", "ok", Actor, projectId: Project.Id);
        await db.SaveChangesAsync(ct);
        return Back("Removed.");
    }

    public async Task<IActionResult> OnPostTestAsync(Guid id, CancellationToken ct)
    {
        if (!await CanEditAsync(ct)) return NotFound();
        var route = await db.Set<NotificationRoute>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == id && r.ProjectId == Project.Id, ct);
        if (route is null) return NotFound();
        if (!(await config.AllAsync(ct)).Any(c => c.Channel == route.Channel && c.Enabled))
            return Back(error: $"{Channels.Label(route.Channel)} is not connected yet (Settings → Channels).");

        var destinations = route.Channel == Channels.WebPush
            ? (await routing.DestinationsAsync(db, Project.Id, "test", ct)).Where(d => d.Channel == Channels.WebPush).Select(d => d.Destination).ToList()
            : [route.Destination];
        if (destinations.Count == 0) return Back(error: "Nobody who can see this project has turned on push on a device yet.");
        var now = clock.GetUtcNow();
        var testId = Guid.CreateVersion7();
        foreach (var dest in destinations)
            db.Outbox.Add(new OutboxMessage
            {
                DedupKey = $"test:{testId:N}:{route.Channel}:{dest}", Channel = route.Channel, Destination = dest, ProjectId = Project.Id,
                Kind = "test", Title = $"Test from Project Monitor · {Project.Name}", Body = $"Sent by {Actor}. Alerts for this project will arrive here.",
                Link = $"/p/{Project.Slug}/integrations", CreatedAt = now, NextAttemptAt = now,
            });
        audit.Add(db, "route.test", "queued", Actor, projectId: Project.Id, detail: $"{route.Channel} {route.Destination}");
        await db.SaveChangesAsync(ct);
        return Back("Test queued; it should arrive within a few seconds.");
    }

    public async Task<IActionResult> OnPostRemindersAsync(int repeatMinutes, CancellationToken ct)
    {
        if (!await CanEditAsync(ct)) return NotFound();
        if (repeatMinutes is not (0 or 15 or 30 or 60 or 120 or 240)) return BadRequest();
        Project.Incidents.RepeatAlertMinutes = repeatMinutes;
        audit.Add(db, "project.reminders", "ok", Actor, projectId: Project.Id, detail: $"{repeatMinutes} min");
        await db.SaveChangesAsync(ct);
        return Back(repeatMinutes == 0 ? "Reminders turned off." : $"Unacknowledged incidents will alert again every {repeatMinutes} minutes.");
    }

    private RedirectResult Back(string? flash = null, string? error = null)
    {
        Flash = flash;
        Error = error;
        return Redirect($"/p/{Project.Slug}/integrations");
    }
}
