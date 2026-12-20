using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using ProjectMonitor.Core.Incidents;
using ProjectMonitor.Core.Projects;
using ProjectMonitor.Features.PageMonitoring.Queries;
using ProjectMonitor.Web;

namespace ProjectMonitor.Pages.Project;

/// <summary>Base for project-scoped pages: loads the project only if the user may access it (404 otherwise).</summary>
public abstract class ProjectPageModel(ProjectContext ctx, IncidentQuery incidents) : PageModel
{
    [BindProperty(SupportsGet = true)] public string Slug { get; set; } = "";
    [BindProperty(SupportsGet = true)] public int? Days { get; set; }

    public Core.Projects.Project Project { get; private set; } = null!;
    public int Range => Periods.Clamp(Days);
    public DateTimeOffset Now { get; } = DateTimeOffset.UtcNow;
    protected ProjectContext Ctx => ctx;

    protected async Task<bool> LoadAsync(string section, CancellationToken ct, bool track = false)
    {
        var project = await ctx.LoadAsync(HttpContext, Slug, ct, track);
        if (project is null) return false;
        Project = project;
        ctx.Days = Range;
        ViewData["Section"] = section;
        ViewData["OpenIncidents"] = await incidents.OpenCountAsync(project.Id, ct);
        return true;
    }

    protected string Actor => User.Identity?.Name ?? "unknown";
    public string Local(DateTimeOffset? t, string format = "MMM d, HH:mm") => Fmt.Local(t, Project.TimeZone, format);
}
