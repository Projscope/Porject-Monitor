using Microsoft.AspNetCore.Mvc;
using ProjectMonitor.Core.Incidents;
using ProjectMonitor.Web;

namespace ProjectMonitor.Pages.Project;

public sealed class IntegrationsModel(ProjectContext ctx, IncidentQuery incidents) : ProjectPageModel(ctx, incidents)
{
    public async Task<IActionResult> OnGetAsync(CancellationToken ct) => await LoadAsync("integrations", ct) ? Page() : NotFound();
}
