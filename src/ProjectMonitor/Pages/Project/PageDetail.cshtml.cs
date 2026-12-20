using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ProjectMonitor.Core.Data;
using ProjectMonitor.Core.Incidents;
using ProjectMonitor.Features.PageMonitoring;
using ProjectMonitor.Features.PageMonitoring.Domain;
using ProjectMonitor.Features.PageMonitoring.Queries;
using ProjectMonitor.Web;

namespace ProjectMonitor.Pages.Project;

public sealed class PageDetailModel(ProjectContext ctx, IncidentQuery incidents, PageStatsQuery stats, PageService pages, AppDbContext db)
    : ProjectPageModel(ctx, incidents)
{
    [BindProperty(SupportsGet = true)] public Guid PageId { get; set; }
    [BindProperty] public PagePriority Priority { get; set; }
    [BindProperty] public int? IntervalMinutes { get; set; }
    [BindProperty] public string? ExpectedText { get; set; }
    [TempData] public string? Flash { get; set; }

    public MonitoredPage Item { get; private set; } = null!;
    public PageLatencyRow? Row { get; private set; }
    public ProjectLatencySummary Summary { get; private set; } = null!;
    public List<PageObservation> Recent { get; private set; } = [];
    public List<Incident> RelatedIncidents { get; private set; } = [];
    public int EffectiveInterval => PageService.IntervalFor(Project, Item);

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (!await LoadAsync("pages", ct) || !await LoadPageAsync(ct)) return NotFound();
        Priority = Item.Priority;
        IntervalMinutes = Item.IntervalOverrideSeconds / 60;
        ExpectedText = Item.ExpectedText;
        Row = (await stats.PagesAsync(Project.Id, Range, includeInactive: true, ct)).FirstOrDefault(r => r.PageId == PageId);
        Summary = await stats.ProjectAsync(Project.Id, Range, PageId, Project.TimeZone, ct);
        Recent = await db.Set<PageObservation>().AsNoTracking().Where(o => o.PageId == PageId)
            .OrderByDescending(o => o.At).Take(40).ToListAsync(ct);
        RelatedIncidents = await db.Incidents.AsNoTracking()
            .Where(i => i.ProjectId == Project.Id && i.Resources.Any(r => r.ResourceId == PageId))
            .OrderByDescending(i => i.OpenedAt).Take(10).ToListAsync(ct);
        return Page();
    }

    public async Task<IActionResult> OnPostSettingsAsync(CancellationToken ct)
    {
        if (!await LoadAsync("pages", ct, track: true) || !await LoadPageAsync(ct, track: true)) return NotFound();
        await pages.UpdatePageAsync(Project, Item, Priority, IntervalMinutes is > 0 ? IntervalMinutes * 60 : null, ExpectedText, Actor, ct);
        Flash = "Saved. A changed interval applies from the next due time.";
        return Redirect($"/p/{Project.Slug}/pages/{PageId}?days={Range}");
    }

    public async Task<IActionResult> OnPostStatusAsync(PageStatus status, CancellationToken ct)
    {
        if (!await LoadAsync("pages", ct, track: true) || !await LoadPageAsync(ct, track: true)) return NotFound();
        await pages.SetStatusAsync(Project, Item, status, Actor, ct);
        Flash = status == PageStatus.Active ? "Page restored; checks resume from its next slot." : $"Page {status.ToString().ToLowerInvariant()}. Checks stopped; history is kept.";
        return Redirect($"/p/{Project.Slug}/pages/{PageId}?days={Range}");
    }

    private async Task<bool> LoadPageAsync(CancellationToken ct, bool track = false)
    {
        var q = db.Set<MonitoredPage>().Include(p => p.Referrers).Where(p => p.Id == PageId && p.ProjectId == Project.Id);
        var page = await (track ? q : q.AsNoTracking()).FirstOrDefaultAsync(ct);
        if (page is null) return false;
        Item = page;
        return true;
    }
}
