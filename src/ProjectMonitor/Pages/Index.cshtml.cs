using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using ProjectMonitor.Core.Security;

namespace ProjectMonitor.Pages;

/// <summary>Sends the user to their first real project, or to registration.</summary>
public sealed class IndexModel(ProjectAccess access) : PageModel
{
    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        var projects = await access.ProjectsAsync(User, ct);
        var first = projects.FirstOrDefault(p => !p.IsDemo) ?? projects.FirstOrDefault();
        return first is null ? Redirect("/projects/new") : Redirect($"/p/{first.Slug}");
    }
}
