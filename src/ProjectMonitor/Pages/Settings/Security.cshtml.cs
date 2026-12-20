using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using ProjectMonitor.Core.Data;
using ProjectMonitor.Core.Security;
using ProjectMonitor.Web;

namespace ProjectMonitor.Pages.Settings;

/// <summary>Settings → Security: locked accounts and source IPs, with manual unlock; recent sign-in audit.</summary>
public sealed class SecurityModel(UserManager<AppUser> users, EscalatingLockout lockout, ProjectAccess access,
    AppDbContext db, AuditLog audit, ProjectContext ctx, TimeProvider clock) : PageModel
{
    public List<AppUser> LockedUsers { get; private set; } = [];
    public IReadOnlyList<LockedSource> LockedSources { get; private set; } = [];
    public List<AuditEntry> Recent { get; private set; } = [];
    public bool IsAdmin { get; private set; }
    [TempData] public string? Flash { get; set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        await ctx.LoadListAsync(HttpContext, ct);
        IsAdmin = await access.IsAdministratorAsync(User);
        if (!IsAdmin) return Page();
        var now = clock.GetUtcNow();
        LockedUsers = await users.Users.Where(u => u.LockoutEnd != null && u.LockoutEnd > now).ToListAsync(ct);
        LockedSources = lockout.Locked();
        Recent = await db.Audit.AsNoTracking().Where(a => a.Action.StartsWith("signin")).OrderByDescending(a => a.Id).Take(30).ToListAsync(ct);
        return Page();
    }

    public async Task<IActionResult> OnPostUnlockUserAsync(string userName, CancellationToken ct)
    {
        if (!await access.IsAdministratorAsync(User)) return Forbid();
        var ok = await SignInService.UnlockAccountAsync(users, userName);
        audit.Add(db, "signin.unlock", ok ? "ok" : "unknown-user", User.Identity!.Name, detail: userName);
        await db.SaveChangesAsync(ct);
        Flash = ok ? $"Unlocked {userName}." : "No such user.";
        return Redirect("/settings/security");
    }

    public async Task<IActionResult> OnPostUnlockSourceAsync(string category, string key, CancellationToken ct)
    {
        if (!await access.IsAdministratorAsync(User)) return Forbid();
        var ok = lockout.Unlock(category, key);
        audit.Add(db, "lockout.unlock-source", ok ? "ok" : "not-locked", User.Identity!.Name, key, detail: category);
        await db.SaveChangesAsync(ct);
        Flash = ok ? $"Unlocked {key}." : "That source was not locked.";
        return Redirect("/settings/security");
    }
}
