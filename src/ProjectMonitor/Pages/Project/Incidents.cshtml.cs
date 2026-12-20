using Microsoft.AspNetCore.Mvc;
using ProjectMonitor.Core.Data;
using ProjectMonitor.Core.Incidents;
using ProjectMonitor.Core.Security;
using ProjectMonitor.Web;

namespace ProjectMonitor.Pages.Project;

public sealed class IncidentsModel(ProjectContext ctx, IncidentQuery incidents, IncidentService service, AppDbContext db, AuditLog audit)
    : ProjectPageModel(ctx, incidents)
{
    [BindProperty(SupportsGet = true)] public int? Number { get; set; }
    [BindProperty(SupportsGet = true)] public string Status { get; set; } = "all";

    public List<Incident> List { get; private set; } = [];
    public Incident? Selected { get; private set; }
    public int AllCount { get; private set; }
    public int OpenCount { get; private set; }
    public int ResolvedCount { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (!await LoadAsync("incidents", ct)) return NotFound();
        var all = await incidents.ListAsync(Project.Id, null, 200, ct);
        AllCount = all.Count;
        OpenCount = all.Count(i => i.IsOpen);
        ResolvedCount = AllCount - OpenCount;
        List = Status switch
        {
            "open" => all.Where(i => i.IsOpen).ToList(),
            "resolved" => all.Where(i => !i.IsOpen).ToList(),
            _ => all,
        };
        var number = Number ?? List.FirstOrDefault()?.Number;
        if (number is { } n)
        {
            Selected = await incidents.GetAsync(Project.Id, n, ct);
            if (Selected is null && Number is not null) return NotFound();
        }
        return Page();
    }

    public async Task<IActionResult> OnPostAcknowledgeAsync(CancellationToken ct)
    {
        if (!await LoadAsync("incidents", ct) || Number is null) return NotFound();
        var incident = await incidents.GetAsync(Project.Id, Number.Value, ct);
        if (incident is null) return NotFound();
        var ok = await service.AcknowledgeAsync(db, incident.Id, Actor, "web", ct);
        audit.Add(db, "incident.acknowledge", ok ? "ok" : "not-open", Actor, projectId: Project.Id, detail: incident.Code);
        await db.SaveChangesAsync(ct);
        return Redirect($"/p/{Project.Slug}/incidents/{Number}?status={Status}");
    }
}
