using Microsoft.AspNetCore.Mvc;
using ProjectMonitor.Core.Data;
using ProjectMonitor.Core.Incidents;
using ProjectMonitor.Core.Projects;
using ProjectMonitor.Core.Security;
using ProjectMonitor.Features.PageMonitoring;
using ProjectMonitor.Web;
using Microsoft.EntityFrameworkCore;

namespace ProjectMonitor.Pages.Project;

public sealed class SettingsModel(ProjectContext ctx, IncidentQuery incidents, PageService pages, ProjectService projects,
    ProjectAccess access, AppDbContext db, AuditLog audit) : ProjectPageModel(ctx, incidents)
{
    [BindProperty] public int CriticalMinutes { get; set; }
    [BindProperty] public int NormalMinutes { get; set; }
    [BindProperty] public int LowMinutes { get; set; }
    [BindProperty] public int TimeoutSeconds { get; set; }
    [BindProperty] public int RecheckSeconds { get; set; }
    [BindProperty] public int MaxRequestsPerMinute { get; set; }
    [BindProperty] public int ConsecutiveFailures { get; set; }
    [BindProperty] public int MaxDepth { get; set; }
    [BindProperty] public int MaxPages { get; set; }
    [BindProperty] public string? ApprovedHosts { get; set; }
    [BindProperty] public string TimeZone { get; set; } = "UTC";
    [TempData] public string? Flash { get; set; }
    public string? Error { get; private set; }
    public double CurrentLoad { get; private set; }
    public List<(string Module, bool Enabled)> ModuleStates { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (!await LoadAsync("settings", ct)) return NotFound();
        Fill();
        await LoadExtrasAsync(ct);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (!await LoadAsync("settings", ct, track: true)) return NotFound();
        if (!await access.IsAdministratorAsync(User) || Project.IsDemo) return Forbid();

        var proposed = new ProjectSchedule
        {
            CriticalIntervalSeconds = CriticalMinutes * 60, NormalIntervalSeconds = NormalMinutes * 60, LowIntervalSeconds = LowMinutes * 60,
            TimeoutSeconds = TimeoutSeconds, RecheckDelaySeconds = Math.Clamp(RecheckSeconds, 5, 3600),
            MaxRequestsPerMinute = MaxRequestsPerMinute, RediscoveryIntervalHours = Project.Schedule.RediscoveryIntervalHours,
        };
        try { TimeZoneInfo.FindSystemTimeZoneById(TimeZone); }
        catch (TimeZoneNotFoundException) { Error = $"Unknown time zone '{TimeZone}'."; }

        Error ??= await pages.UpdateScheduleAsync(Project, proposed, Actor, ct);
        if (Error is not null)
        {
            await LoadExtrasAsync(ct);
            return Page();
        }
        Project.Incidents.ConsecutiveFailures = Math.Clamp(ConsecutiveFailures, 1, 20);
        Project.Crawl.MaxDepth = Math.Clamp(MaxDepth, 0, 10);
        Project.Crawl.MaxPages = Math.Clamp(MaxPages, 1, 5000);
        Project.ApprovedHosts = (ApprovedHosts ?? "").Split([',', ' ', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(h => h.ToLowerInvariant()).Distinct().ToList();
        Project.TimeZone = TimeZone;
        audit.Add(db, "project.settings", "ok", Actor, projectId: Project.Id);
        await db.SaveChangesAsync(ct);
        Flash = "Settings saved. New intervals apply from each page's next due time.";
        return Redirect($"/p/{Project.Slug}/settings");
    }

    public async Task<IActionResult> OnPostModuleAsync(string module, bool enable, CancellationToken ct)
    {
        if (!await LoadAsync("settings", ct, track: true)) return NotFound();
        if (!await access.IsAdministratorAsync(User) || Project.IsDemo) return Forbid();
        if (!projects.AvailableModules.Contains(module)) return BadRequest();
        await projects.SetModuleEnabledAsync(Project, module, enable, Actor, ct);
        Flash = enable ? $"{module} enabled; checks resume from new due times." : $"{module} disabled. Queued work is skipped; history is kept.";
        return Redirect($"/p/{Project.Slug}/settings");
    }

    private void Fill()
    {
        var s = Project.Schedule;
        CriticalMinutes = s.CriticalIntervalSeconds / 60; NormalMinutes = s.NormalIntervalSeconds / 60; LowMinutes = s.LowIntervalSeconds / 60;
        TimeoutSeconds = s.TimeoutSeconds; RecheckSeconds = s.RecheckDelaySeconds; MaxRequestsPerMinute = s.MaxRequestsPerMinute;
        ConsecutiveFailures = Project.Incidents.ConsecutiveFailures; MaxDepth = Project.Crawl.MaxDepth; MaxPages = Project.Crawl.MaxPages;
        ApprovedHosts = string.Join(", ", Project.ApprovedHosts); TimeZone = Project.TimeZone;
    }

    private async Task LoadExtrasAsync(CancellationToken ct)
    {
        CurrentLoad = await pages.RequiredRequestsPerMinuteAsync(Project, Project.Schedule, ct);
        var rows = await db.ProjectModules.AsNoTracking().Where(m => m.ProjectId == Project.Id).ToListAsync(ct);
        ModuleStates = projects.AvailableModules.Select(m => (m, rows.Any(r => r.Module == m && r.Enabled))).ToList();
    }
}
