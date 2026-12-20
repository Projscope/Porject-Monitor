using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ProjectMonitor.Core.Data;
using ProjectMonitor.Core.Incidents;
using ProjectMonitor.Features.PageMonitoring.Domain;
using ProjectMonitor.Features.PageMonitoring.Queries;
using ProjectMonitor.Web;

namespace ProjectMonitor.Pages.Project;

public sealed class OverviewModel(ProjectContext ctx, IncidentQuery incidents, PageStatsQuery stats, AppDbContext db)
    : ProjectPageModel(ctx, incidents)
{
    [BindProperty(SupportsGet = true, Name = "focus")] public Guid? SelectedPage { get; set; }

    public ProjectLatencySummary Summary { get; private set; } = null!;
    public int MonitoredPages { get; private set; }
    public int OpenIncidents { get; private set; }
    public Incident? ActiveIncident { get; private set; }
    public List<(Guid Id, string Url)> PageOptions { get; private set; } = [];
    public DiscoveryRun? LastDiscovery { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (!await LoadAsync("overview", ct)) return NotFound();
        var pages = await db.Set<MonitoredPage>().AsNoTracking()
            .Where(p => p.ProjectId == Project.Id && p.Status == PageStatus.Active)
            .OrderBy(p => p.Priority).ThenBy(p => p.Url).Select(p => new { p.Id, p.Url }).ToListAsync(ct);
        PageOptions = pages.Select(p => (p.Id, p.Url)).ToList();
        if (SelectedPage is { } sp && !PageOptions.Any(p => p.Id == sp)) SelectedPage = null;

        MonitoredPages = pages.Count;
        Summary = await stats.ProjectAsync(Project.Id, Range, SelectedPage, Project.TimeZone, ct);
        OpenIncidents = (int)ViewData["OpenIncidents"]!;
        ActiveIncident = await incidents.LatestOpenAsync(Project.Id, ct);
        LastDiscovery = await db.Set<DiscoveryRun>().AsNoTracking().Where(r => r.ProjectId == Project.Id)
            .OrderByDescending(r => r.StartedAt).FirstOrDefaultAsync(ct);
        return Page();
    }
}
