using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ProjectMonitor.Core.Data;
using ProjectMonitor.Core.Incidents;
using ProjectMonitor.Core.Projects;
using ProjectMonitor.Core.Scheduling;
using ProjectMonitor.Features.PageMonitoring;
using ProjectMonitor.Features.PageMonitoring.Discovery;
using ProjectMonitor.Features.PageMonitoring.Domain;
using ProjectMonitor.Features.PageMonitoring.Queries;
using ProjectMonitor.Web;

namespace ProjectMonitor.Pages.Project;

public sealed class PagesModel(
    ProjectContext ctx, IncidentQuery incidents, PageStatsQuery stats, PageService pages,
    ManualTriggerService manual, AppDbContext db) : ProjectPageModel(ctx, incidents)
{
    [BindProperty(SupportsGet = true)] public string Sort { get; set; } = "regression";
    [BindProperty(SupportsGet = true)] public string Show { get; set; } = "active";
    [BindProperty(SupportsGet = true, Name = "focus")] public Guid? SelectedPage { get; set; }
    [BindProperty] public string? NewUrl { get; set; }
    [BindProperty] public PagePriority NewPriority { get; set; } = PagePriority.Normal;
    [TempData] public string? Flash { get; set; }

    public IReadOnlyList<PageLatencyRow> Rows { get; private set; } = [];
    public ProjectLatencySummary? Selected { get; private set; }
    public PageLatencyRow? SelectedRow { get; private set; }
    public DiscoveryRun? LastDiscovery { get; private set; }
    public bool DiscoveryRunning { get; private set; }

    public string Query(string? sort = null, string? show = null, int? days = null, Guid? page = null) =>
        $"?days={days ?? Range}&sort={sort ?? Sort}&show={show ?? Show}" + ((page ?? SelectedPage) is { } p ? $"&focus={p}" : "");

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (!await LoadAsync("pages", ct)) return NotFound();
        var all = await stats.PagesAsync(Project.Id, Range, includeInactive: Show == "all", ct);
        IEnumerable<PageLatencyRow> rows = Show switch
        {
            "problems" => all.Where(r => r.LastOutcome is not null and not CheckOutcome.Success || r.MissingFromDiscovery || (r.P95ChangePct ?? 0) > 0.2),
            "missing" => all.Where(r => r.MissingFromDiscovery),
            _ => all,
        };
        rows = Sort switch
        {
            "p95" => rows.OrderByDescending(r => r.Current.P95Ms ?? -1),
            "url" => rows.OrderBy(r => r.Url, StringComparer.Ordinal),
            "status" => rows.OrderByDescending(r => r.LastOutcome is not null and not CheckOutcome.Success).ThenBy(r => r.Url, StringComparer.Ordinal),
            "priority" => rows.OrderBy(r => r.Priority).ThenBy(r => r.Url, StringComparer.Ordinal),
            // Regression: largest absolute p95 increase first; rows without a baseline last, then by URL (deterministic).
            _ => rows.OrderBy(r => r.P95ChangeMs is null).ThenByDescending(r => r.P95ChangeMs ?? 0).ThenBy(r => r.Url, StringComparer.Ordinal),
        };
        Rows = rows.ToList();

        var chosen = SelectedPage ?? all.FirstOrDefault(r => r.Url == UrlNormalizer.Normalize(Project.BaseUrl))?.PageId ?? all.FirstOrDefault()?.PageId;
        if (chosen is { } id && all.Any(r => r.PageId == id))
        {
            Selected = await stats.ProjectAsync(Project.Id, Range, id, Project.TimeZone, ct);
            SelectedRow = all.First(r => r.PageId == id);
        }

        LastDiscovery = await db.Set<DiscoveryRun>().AsNoTracking().Where(r => r.ProjectId == Project.Id)
            .OrderByDescending(r => r.StartedAt).FirstOrDefaultAsync(ct);
        var job = await db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.ProjectId == Project.Id && j.CheckType == CheckTypes.Discovery, ct);
        DiscoveryRunning = job is { LeaseId: not null } || (job is { Paused: false } && job.DueAt <= Now);
        return Page();
    }

    /// <summary>Check now: only requests work; the worker runs the probe. Returns JSON for the dashboard script.</summary>
    public async Task<IActionResult> OnPostCheckAsync(Guid pageId, CancellationToken ct)
    {
        if (!await LoadAsync("pages", ct)) return NotFound();
        if (!await db.Set<MonitoredPage>().AnyAsync(p => p.Id == pageId && p.ProjectId == Project.Id, ct)) return NotFound();
        var result = await manual.RequestAsync(Project.Id, Modules.PageMonitoring, CheckTypes.PageProbe, pageId, Actor, ct);
        return Respond(result);
    }

    public async Task<IActionResult> OnPostCheckAllAsync(CancellationToken ct)
    {
        if (!await LoadAsync("pages", ct)) return NotFound();
        if (await manual.CheckProjectLimitAsync(Project.Id, "check-all", ct) is { } limited) return Respond(limited);
        var ids = await db.Set<MonitoredPage>().Where(p => p.ProjectId == Project.Id && p.Status == PageStatus.Active)
            .Select(p => p.Id).ToListAsync(ct);
        var queued = 0;
        foreach (var id in ids)
        {
            var r = await manual.RequestAsync(Project.Id, Modules.PageMonitoring, CheckTypes.PageProbe, id, Actor, ct);
            if (r.Outcome is ManualRequestOutcome.Queued or ManualRequestOutcome.Merged) queued++;
        }
        db.Audit.Add(new() { At = DateTimeOffset.UtcNow, Action = "check-all", Outcome = "queued", Actor = Actor, ProjectId = Project.Id, Detail = $"{queued} pages" });
        await db.SaveChangesAsync(ct);
        return Respond(new ManualRequestResult(ManualRequestOutcome.Queued, $"Checks queued for {queued} pages. Requests stay within the project's rate limit."));
    }

    public async Task<IActionResult> OnPostRediscoverAsync(CancellationToken ct)
    {
        if (!await LoadAsync("pages", ct)) return NotFound();
        if (await manual.CheckProjectLimitAsync(Project.Id, "rediscover", ct) is { } limited) return Respond(limited);
        var r = await manual.RequestAsync(Project.Id, Modules.PageMonitoring, CheckTypes.Discovery, null, Actor, ct, ManualTriggerService.PerProjectLimit);
        if (r.Outcome == ManualRequestOutcome.Queued)
        {
            db.Audit.Add(new() { At = DateTimeOffset.UtcNow, Action = "rediscover", Outcome = "queued", Actor = Actor, ProjectId = Project.Id });
            await db.SaveChangesAsync(ct);
        }
        return Respond(r.Outcome == ManualRequestOutcome.Queued ? r with { Message = "Discovery queued." } : r);
    }

    public async Task<IActionResult> OnPostAddAsync(CancellationToken ct)
    {
        if (!await LoadAsync("pages", ct, track: true)) return NotFound();
        var (page, error) = await pages.AddManualPageAsync(Project, NewUrl ?? "", NewPriority, Actor, ct);
        Flash = error ?? $"Added {page!.Url}. Its first check is queued.";
        return Redirect("/p/" + Project.Slug + "/pages" + Query());
    }

    private IActionResult Respond(ManualRequestResult r)
    {
        if (Request.Headers.Accept.ToString().Contains("application/json"))
            return new JsonResult(new { outcome = r.Outcome.ToString().ToLowerInvariant(), message = r.Message, retryAt = r.RetryAt })
            { StatusCode = r.Outcome == ManualRequestOutcome.RateLimited ? 429 : r.Outcome == ManualRequestOutcome.Refused ? 409 : 202 };
        Flash = r.Message;
        return Redirect("/p/" + Project.Slug + "/pages" + Query());
    }
}
