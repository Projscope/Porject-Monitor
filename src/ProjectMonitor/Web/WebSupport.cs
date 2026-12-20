using System.Globalization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using ProjectMonitor.Core.Data;
using ProjectMonitor.Core.Projects;
using ProjectMonitor.Core.Scheduling;
using ProjectMonitor.Core.Security;
using ProjectMonitor.Features.PageMonitoring.Domain;

namespace ProjectMonitor.Web;

/// <summary>Sends every request to /setup until the first administrator exists.</summary>
public sealed class SetupRedirectMiddleware(RequestDelegate next)
{
    private static volatile bool _hasUsers;

    public async Task InvokeAsync(HttpContext ctx, UserManager<AppUser> users)
    {
        if (!_hasUsers)
        {
            _hasUsers = await users.Users.AnyAsync();
            var path = ctx.Request.Path;
            if (!_hasUsers && !path.StartsWithSegments("/setup") && !path.StartsWithSegments("/css")
                && !path.StartsWithSegments("/js") && !path.StartsWithSegments("/healthz")
                && !path.StartsWithSegments("/api") && !path.StartsWithSegments("/mcp") && !path.StartsWithSegments("/favicon.ico"))
            {
                ctx.Response.Redirect("/setup");
                return;
            }
        }
        await next(ctx);
    }

    public static void MarkHasUsers() => _hasUsers = true;
}

/// <summary>The project selected in the sidebar, plus the user's accessible projects, for the layout.</summary>
public sealed class ProjectContext(ProjectAccess access)
{
    public Project? Current { get; private set; }
    public List<Project> Projects { get; private set; } = [];
    public int Days { get; set; } = 30;

    public async Task<Project?> LoadAsync(HttpContext http, string? slug, CancellationToken ct, bool track = false)
    {
        Projects = await access.ProjectsAsync(http.User, ct);
        Current = slug is null ? null : await access.FindAsync(http.User, slug, ct, track);
        return Current;
    }

    public async Task LoadListAsync(HttpContext http, CancellationToken ct) => Projects = await access.ProjectsAsync(http.User, ct);
}

public static class UrlTools
{
    public static string Path(string url) => Features.PageMonitoring.Discovery.UrlNormalizer.DisplayPath(url);
}

public static class Fmt
{
    public static string Ms(double? ms) => ms is null ? "—" : $"{ms.Value:0} ms";
    public static string Pct(double? v, int decimals = 1) => v is null ? "—" : (v.Value * 100).ToString("F" + decimals, CultureInfo.InvariantCulture) + "%";

    public static string SignedPct(double? v) => v is null ? "—" : (v.Value >= 0 ? "+" : "−") + Math.Abs(v.Value * 100).ToString("0", CultureInfo.InvariantCulture) + "%";
    public static string SignedMs(double? v) => v is null ? "—" : (v.Value >= 0 ? "+" : "−") + Math.Abs(v.Value).ToString("0", CultureInfo.InvariantCulture) + " ms";

    public static string Local(DateTimeOffset? t, string tz, string format = "MMM d, HH:mm")
    {
        if (t is null) return "—";
        try { return TimeZoneInfo.ConvertTime(t.Value, TimeZoneInfo.FindSystemTimeZoneById(tz)).ToString(format, CultureInfo.InvariantCulture); }
        catch (TimeZoneNotFoundException) { return t.Value.UtcDateTime.ToString(format, CultureInfo.InvariantCulture) + " UTC"; }
    }

    public static string Ago(DateTimeOffset? t, DateTimeOffset now)
    {
        if (t is null) return "never";
        var d = now - t.Value;
        if (d.TotalSeconds < 0) d = -d;
        return d.TotalSeconds < 60 ? $"{d.TotalSeconds:0}s ago" : d.TotalMinutes < 60 ? $"{d.TotalMinutes:0}m ago"
            : d.TotalHours < 48 ? $"{d.TotalHours:0}h ago" : $"{d.TotalDays:0}d ago";
    }

    public static string In(DateTimeOffset? t, DateTimeOffset now)
    {
        if (t is null) return "—";
        var d = t.Value - now;
        if (d.TotalSeconds <= 0) return "due now";
        return d.TotalSeconds < 60 ? $"in {d.TotalSeconds:0}s" : d.TotalMinutes < 60 ? $"in {d.TotalMinutes:0}m" : $"in {d.TotalHours:0.#}h";
    }

    public static (string Css, string Label) Outcome(CheckOutcome? o, int? status) => o switch
    {
        null => ("neutral", "Never checked"),
        CheckOutcome.Success => ("ok", status is null ? "OK" : $"OK · {status}"),
        CheckOutcome.HttpError => ("bad", $"HTTP {status}"),
        CheckOutcome.Timeout => ("bad", "Timeout"),
        CheckOutcome.NetworkError => ("bad", "Unreachable"),
        CheckOutcome.ContentMismatch => ("warn", "Content mismatch"),
        CheckOutcome.Blocked => ("warn", "Blocked"),
        _ => ("neutral", o.ToString()!),
    };

    public static string Interval(int seconds) =>
        seconds % 3600 == 0 ? $"{seconds / 3600} h" : seconds % 60 == 0 ? $"{seconds / 60} min" : $"{seconds} s";
}

public static class Endpoints
{
    /// <summary>
    /// Small JSON endpoints for the dashboard's few lines of JavaScript. Read-only, except the CSRF-protected
    /// "check now" which only requests work from the worker.
    /// </summary>
    public static void MapProjectMonitorEndpoints(this WebApplication app)
    {
        app.MapGet("/p/{slug}/pages/{pageId:guid}/status", async (string slug, Guid pageId, HttpContext http,
            ProjectAccess access, AppDbContext db, TimeProvider clock, CancellationToken ct) =>
        {
            var project = await access.FindAsync(http.User, slug, ct);
            if (project is null) return Results.NotFound();
            var page = await db.Set<MonitoredPage>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == pageId && p.ProjectId == project.Id, ct);
            if (page is null) return Results.NotFound();
            var job = await db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.ResourceId == pageId && j.CheckType == CheckTypes.PageProbe, ct);
            var now = clock.GetUtcNow();
            var running = job?.LeaseId is not null && job.LeaseExpiresAt > now;
            var queued = !running && job is { Paused: false } && job.DueAt <= now;
            var (css, label) = Fmt.Outcome(page.LastOutcome, page.LastStatusCode);
            return Results.Ok(new
            {
                state = running ? "running" : queued ? "queued" : "idle",
                lastCheckedAt = page.LastCheckedAt,
                lastChecked = Fmt.Ago(page.LastCheckedAt, now),
                outcome = label,
                outcomeCss = css,
                nextDue = job is { Paused: false } ? Fmt.In(job.DueAt, now) : "paused",
            });
        });
    }
}
