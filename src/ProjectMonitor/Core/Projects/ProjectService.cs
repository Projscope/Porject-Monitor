using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using ProjectMonitor.Core.Data;
using ProjectMonitor.Core.Scheduling;
using ProjectMonitor.Core.Security;

namespace ProjectMonitor.Core.Projects;

/// <summary>Implemented by each module that needs to react when it is enabled or disabled for a project.</summary>
public interface IModuleLifecycle
{
    string Module { get; }
    Task OnEnabledAsync(AppDbContext db, Project project, CancellationToken ct);
    Task OnDisabledAsync(AppDbContext db, Project project, CancellationToken ct);
}

public sealed record RegisterProject(
    string Name,
    string BaseUrl,
    string Environment,
    IReadOnlyList<string> ApprovedHosts,
    string TimeZone,
    bool AllowPrivateAddresses,
    int? NormalIntervalSeconds = null);

public sealed partial class ProjectService(
    AppDbContext db,
    IEnumerable<IModuleLifecycle> lifecycles,
    JobHandlerRegistry registry,
    AuditLog audit,
    WorkerSignal signal,
    TimeProvider clock)
{
    public IEnumerable<string> AvailableModules => registry.Modules;

    public async Task<(Project? Project, string? Error)> RegisterAsync(RegisterProject r, string actor, CancellationToken ct)
    {
        if (!Uri.TryCreate(r.BaseUrl.Trim(), UriKind.Absolute, out var baseUri)
            || (baseUri.Scheme != Uri.UriSchemeHttps && baseUri.Scheme != Uri.UriSchemeHttp))
            return (null, "Enter an absolute http or https URL, for example https://example.com/.");
        if (string.IsNullOrWhiteSpace(r.Name)) return (null, "Enter a project name.");
        try { TimeZoneInfo.FindSystemTimeZoneById(r.TimeZone); }
        catch (TimeZoneNotFoundException) { return (null, $"Unknown time zone '{r.TimeZone}'."); }

        var slug = await UniqueSlugAsync(r.Name, ct);
        var project = new Project
        {
            Name = r.Name.Trim(),
            Slug = slug,
            BaseUrl = new Uri(baseUri, "/").AbsoluteUri,
            Environment = string.IsNullOrWhiteSpace(r.Environment) ? "production" : r.Environment.Trim(),
            ApprovedHosts = r.ApprovedHosts.Select(h => h.Trim().ToLowerInvariant()).Where(h => h.Length > 0).Distinct().ToList(),
            TimeZone = r.TimeZone,
            AllowPrivateAddresses = r.AllowPrivateAddresses,
            CreatedAt = clock.GetUtcNow(),
        };
        if (r.NormalIntervalSeconds is { } n)
            project.Schedule.NormalIntervalSeconds = Math.Clamp(n, ProjectSchedule.MinIntervalSeconds, ProjectSchedule.MaxIntervalSeconds);

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        db.Projects.Add(project);
        await db.SaveChangesAsync(ct);
        audit.Add(db, "project.register", "ok", actor, projectId: project.Id, detail: project.BaseUrl);
        await db.SaveChangesAsync(ct);
        await SetModuleEnabledAsync(project, Modules.PageMonitoring, true, actor, ct);
        await tx.CommitAsync(ct);
        signal.Wake();
        return (project, null);
    }

    /// <summary>
    /// Enabling resumes from a new due time. Disabling stops future work (queued jobs are skipped at
    /// dispatch), keeps history, and leaves other projects and modules running.
    /// </summary>
    public async Task SetModuleEnabledAsync(Project project, string module, bool enabled, string actor, CancellationToken ct)
    {
        var row = await db.ProjectModules.FirstOrDefaultAsync(m => m.ProjectId == project.Id && m.Module == module, ct);
        if (row is null)
        {
            row = new ProjectModule { ProjectId = project.Id, Module = module };
            db.ProjectModules.Add(row);
        }
        else if (row.Enabled == enabled) return;

        row.Enabled = enabled;
        row.ChangedAt = clock.GetUtcNow();
        foreach (var lifecycle in lifecycles.Where(l => l.Module == module))
        {
            if (enabled) await lifecycle.OnEnabledAsync(db, project, ct);
            else await lifecycle.OnDisabledAsync(db, project, ct);
        }
        audit.Add(db, enabled ? "module.enable" : "module.disable", "ok", actor, projectId: project.Id, detail: module);
        await db.SaveChangesAsync(ct);
        signal.Wake();
    }

    private async Task<string> UniqueSlugAsync(string name, CancellationToken ct)
    {
        var baseSlug = SlugRegex().Replace(name.Trim().ToLowerInvariant(), "-").Trim('-');
        if (baseSlug.Length == 0) baseSlug = "project";
        if (baseSlug.Length > 60) baseSlug = baseSlug[..60];
        var slug = baseSlug;
        for (var i = 2; await db.Projects.AnyAsync(p => p.Slug == slug, ct); i++) slug = $"{baseSlug}-{i}";
        return slug;
    }

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex SlugRegex();
}
