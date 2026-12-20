using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ProjectMonitor.Core.AiAccess;
using ProjectMonitor.Core.Data;
using ProjectMonitor.Core.Notifications;
using ProjectEntity = ProjectMonitor.Core.Projects.Project;
using ProjectMonitor.Core.Security;
using ProjectMonitor.Web;

namespace ProjectMonitor.Pages.Settings;

/// <summary>
/// Settings → AI access (administrators): issue, rotate and revoke tokens for AI clients, see last use, and unlock
/// sources locked out for invalid tokens. A new token is shown once, in the response to the request that made it.
/// </summary>
public sealed class AiAccessModel(
    ProjectAccess access, ProjectContext ctx, AiTokenService tokens, AiLockout lockout, AppDbContext db, AuditLog audit,
    IOptions<AppOptions> app, TimeProvider clock) : PageModel
{
    public bool IsAdmin { get; private set; }
    public List<AiToken> Tokens { get; private set; } = [];
    public List<ProjectEntity> Projects { get; private set; } = [];
    public IReadOnlyList<LockedSource> Locked { get; private set; } = [];
    public string PublicUrl => app.Value.PublicUrl.TrimEnd('/');
    /// <summary>Set only in the response that created or rotated a token.</summary>
    public string? NewToken { get; private set; }
    public string? NewTokenName { get; private set; }
    public string? Error { get; private set; }
    [TempData] public string? Flash { get; set; }

    [BindProperty] public string? Name { get; set; }
    [BindProperty] public string? Client { get; set; }
    [BindProperty] public List<Guid> ProjectIds { get; set; } = [];
    [BindProperty] public List<string> Scopes { get; set; } = [AiScopes.Monitoring];
    [BindProperty] public int ValidDays { get; set; } = 90;

    private async Task LoadAsync(CancellationToken ct)
    {
        await ctx.LoadListAsync(HttpContext, ct);
        IsAdmin = await access.IsAdministratorAsync(User);
        if (!IsAdmin) return;
        Tokens = await db.Set<AiToken>().AsNoTracking().OrderBy(t => t.RevokedAt != null).ThenByDescending(t => t.CreatedAt).ToListAsync(ct);
        Projects = await db.Projects.AsNoTracking().OrderBy(p => p.IsDemo).ThenBy(p => p.Name).ToListAsync(ct);
        Locked = lockout.Inner.Locked();
    }

    public string ProjectNames(AiToken t) =>
        string.Join(", ", t.ProjectIds.Select(id => Projects.FirstOrDefault(p => p.Id == id)?.Name ?? "(deleted project)"));

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        await LoadAsync(ct);
        return Page();
    }

    private string Actor => User.Identity!.Name!;

    public async Task<IActionResult> OnPostCreateAsync(CancellationToken ct)
    {
        if (!await access.IsAdministratorAsync(User)) return Forbid();
        var (token, plain, error) = await tokens.CreateAsync(new NewAiToken(Name ?? "", Client, ProjectIds, Scopes, ValidDays), Actor, ct);
        await LoadAsync(ct);
        if (error is not null) { Error = error; return Page(); }
        return ShowOnce(token!, plain!);
    }

    public async Task<IActionResult> OnPostRotateAsync(Guid id, CancellationToken ct)
    {
        if (!await access.IsAdministratorAsync(User)) return Forbid();
        var (token, plain) = await tokens.RotateAsync(id, Actor, ct);
        await LoadAsync(ct);
        if (token is null) { Error = "Only active tokens can be rotated."; return Page(); }
        return ShowOnce(token, plain!);
    }

    private PageResult ShowOnce(AiToken token, string plain)
    {
        // The token is in this response only: never cached, stored or redirected through TempData.
        Response.Headers.CacheControl = "no-store";
        Response.Headers.Pragma = "no-cache";
        NewToken = plain;
        NewTokenName = token.Name;
        ModelState.Clear();   // the form below starts empty again
        Name = Client = null;
        ProjectIds = [];
        Scopes = [AiScopes.Monitoring];
        ValidDays = 90;
        return Page();
    }

    public async Task<IActionResult> OnPostRevokeAsync(Guid id, CancellationToken ct)
    {
        if (!await access.IsAdministratorAsync(User)) return Forbid();
        Flash = await tokens.RevokeAsync(id, Actor, ct) ? "Token revoked. Requests with it are refused from now on." : "That token was already revoked.";
        return Redirect("/settings/ai-access");
    }

    public async Task<IActionResult> OnPostUnlockAsync(string ip, CancellationToken ct)
    {
        if (!await access.IsAdministratorAsync(User)) return Forbid();
        var ok = lockout.Inner.Unlock(AiLockout.Category, ip);
        audit.Add(db, "ai.unlock", ok ? "ok" : "not-locked", Actor, ip);
        await db.SaveChangesAsync(ct);
        Flash = ok ? $"Unlocked {ip}." : "That address was not locked.";
        return Redirect("/settings/ai-access");
    }

    public string Status(AiToken t)
    {
        var now = clock.GetUtcNow();
        return t.RevokedAt is not null ? "revoked" : t.ExpiresAt <= now ? "expired" : t.ExpiresAt - now < TimeSpan.FromDays(7) ? "expiring" : "active";
    }
}
