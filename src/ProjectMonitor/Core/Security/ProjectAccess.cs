using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using ProjectMonitor.Core.Data;
using ProjectMonitor.Core.Projects;

namespace ProjectMonitor.Core.Security;

/// <summary>Grants a non-administrator access to one project.</summary>
public sealed class ProjectMember
{
    public Guid ProjectId { get; set; }
    public required string UserId { get; set; }
    public DateTimeOffset AddedAt { get; set; }
}

/// <summary>
/// Project-scoped authorization used by every page, endpoint and (later) API/MCP query. Administrators
/// can see all projects; other users only projects they are members of.
/// </summary>
public sealed class ProjectAccess(AppDbContext db, UserManager<AppUser> users)
{
    private AppUser? _user;

    private async Task<AppUser?> UserAsync(ClaimsPrincipal principal)
        => _user ??= principal.Identity?.IsAuthenticated == true ? await users.GetUserAsync(principal) : null;

    public async Task<bool> IsAdministratorAsync(ClaimsPrincipal principal) => (await UserAsync(principal))?.IsAdministrator == true;

    public async Task<List<Project>> ProjectsAsync(ClaimsPrincipal principal, CancellationToken ct)
    {
        var user = await UserAsync(principal);
        if (user is null) return [];
        var query = db.Projects.AsNoTracking();
        if (!user.IsAdministrator)
            query = query.Where(p => db.Set<ProjectMember>().Any(m => m.ProjectId == p.Id && m.UserId == user.Id));
        return await query.OrderBy(p => p.IsDemo).ThenBy(p => p.Name).ToListAsync(ct);
    }

    /// <summary>Projects a specific user may see (chat commands, where there is no ClaimsPrincipal).</summary>
    public async Task<List<Project>> ProjectsForUserAsync(AppUser user, CancellationToken ct)
    {
        var query = db.Projects.AsNoTracking();
        if (!user.IsAdministrator)
            query = query.Where(p => db.Set<ProjectMember>().Any(m => m.ProjectId == p.Id && m.UserId == user.Id));
        return await query.OrderBy(p => p.IsDemo).ThenBy(p => p.Name).ToListAsync(ct);
    }

    public async Task<bool> CanAccessAsync(AppUser user, Guid projectId, CancellationToken ct)
        => user.IsAdministrator || await db.Set<ProjectMember>().AnyAsync(m => m.ProjectId == projectId && m.UserId == user.Id, ct);

    /// <summary>Returns the project only if the user may access it; callers return 404 otherwise.</summary>
    public async Task<Project?> FindAsync(ClaimsPrincipal principal, string slug, CancellationToken ct, bool track = false)
    {
        var user = await UserAsync(principal);
        if (user is null) return null;
        var query = track ? db.Projects : db.Projects.AsNoTracking();
        var project = await query.FirstOrDefaultAsync(p => p.Slug == slug, ct);
        if (project is null) return null;
        if (user.IsAdministrator) return project;
        return await db.Set<ProjectMember>().AnyAsync(m => m.ProjectId == project.Id && m.UserId == user.Id, ct) ? project : null;
    }
}

internal sealed class ProjectMemberConfig : Microsoft.EntityFrameworkCore.IEntityTypeConfiguration<ProjectMember>
{
    public void Configure(Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<ProjectMember> e)
    {
        e.ToTable("project_members", "core");
        e.HasKey(m => new { m.ProjectId, m.UserId });
        e.HasOne<Project>().WithMany().HasForeignKey(m => m.ProjectId).OnDelete(DeleteBehavior.Restrict);
        e.HasOne<AppUser>().WithMany().HasForeignKey(m => m.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}
