using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using ProjectMonitor.Core.Projects;
using ProjectMonitor.Core.Security;
using ProjectMonitor.Web;

namespace ProjectMonitor.Pages.Projects;

public sealed class NewModel(ProjectService projects, ProjectAccess access, ProjectContext ctx) : PageModel
{
    [BindProperty] public string Name { get; set; } = "";
    [BindProperty] public string BaseUrl { get; set; } = "";
    [BindProperty] public string? Environment { get; set; } = "production";
    [BindProperty] public string? ApprovedHosts { get; set; }
    [BindProperty] public string? TimeZone { get; set; } = "UTC";
    [BindProperty] public int NormalIntervalMinutes { get; set; } = 5;
    [BindProperty] public bool AllowPrivateAddresses { get; set; }
    public string? Error { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (!await access.IsAdministratorAsync(User)) return Forbid();
        await ctx.LoadListAsync(HttpContext, ct);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (!await access.IsAdministratorAsync(User)) return Forbid();
        var hosts = (ApprovedHosts ?? "").Split([',', ' ', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var (project, error) = await projects.RegisterAsync(new RegisterProject(Name ?? "", BaseUrl ?? "", Environment ?? "", hosts,
            string.IsNullOrWhiteSpace(TimeZone) ? "UTC" : TimeZone.Trim(), AllowPrivateAddresses, NormalIntervalMinutes * 60), User.Identity!.Name!, ct);
        if (project is null)
        {
            Error = error;
            await ctx.LoadListAsync(HttpContext, ct);
            return Page();
        }
        return Redirect($"/p/{project.Slug}/pages?registered=1");
    }
}
