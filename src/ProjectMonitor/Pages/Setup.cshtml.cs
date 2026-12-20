using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using ProjectMonitor.Core.Data;
using ProjectMonitor.Core.Security;
using ProjectMonitor.Web;

namespace ProjectMonitor.Pages;

/// <summary>First-run setup: creates the first administrator, then disappears (404).</summary>
public sealed class SetupModel(UserManager<AppUser> users, SignInManager<AppUser> signIn, AppDbContext db, AuditLog audit) : PageModel
{
    [BindProperty] public string UserName { get; set; } = "";
    [BindProperty] public string Password { get; set; } = "";
    [BindProperty] public string TimeZone { get; set; } = "UTC";
    public List<string> Errors { get; } = [];

    public async Task<IActionResult> OnGetAsync() => await users.Users.AnyAsync() ? NotFound() : Page();

    public async Task<IActionResult> OnPostAsync()
    {
        if (await users.Users.AnyAsync()) return NotFound();
        try { TimeZoneInfo.FindSystemTimeZoneById(TimeZone); }
        catch (TimeZoneNotFoundException) { Errors.Add($"Unknown time zone '{TimeZone}'."); return Page(); }

        var user = new AppUser { UserName = UserName.Trim(), IsAdministrator = true, TimeZone = TimeZone, LockoutEnabled = true };
        var result = await users.CreateAsync(user, Password);
        Password = "";
        if (!result.Succeeded)
        {
            Errors.AddRange(result.Errors.Select(e => e.Description));
            return Page();
        }
        audit.Add(db, "setup.admin-created", "ok", user.UserName, HttpContext.Connection.RemoteIpAddress?.ToString());
        await db.SaveChangesAsync();
        SetupRedirectMiddleware.MarkHasUsers();
        await signIn.SignInAsync(user, isPersistent: false);
        return Redirect("/projects/new");
    }
}
