using Microsoft.EntityFrameworkCore;
using ProjectMonitor.Core.Data;
using ProjectMonitor.Core.Projects;
using ProjectMonitor.Core.Scheduling;
using ProjectMonitor.Core.Security;
using ProjectMonitor.Features.PageMonitoring.Discovery;
using ProjectMonitor.Features.PageMonitoring.Domain;
using ProjectMonitor.Features.PageMonitoring.Probing;

namespace ProjectMonitor.Features.PageMonitoring;

/// <summary>Page inventory changes and their schedules. Writes only configuration, never observations.</summary>
public sealed class PageService(AppDbContext db, AuditLog audit, WorkerSignal signal, TimeProvider clock)
{
    public static int IntervalFor(Project project, MonitoredPage page) =>
        page.Status != PageStatus.Active ? 0
        : page.IntervalOverrideSeconds ?? page.Priority switch
        {
            PagePriority.Critical => project.Schedule.CriticalIntervalSeconds,
            PagePriority.Low => project.Schedule.LowIntervalSeconds,
            _ => project.Schedule.NormalIntervalSeconds,
        };

    /// <summary>
    /// Records the interval in force (for coverage) and updates the page's job. A changed interval takes
    /// effect from the next due time; <paramref name="dueNow"/> runs a first check immediately.
    /// </summary>
    public async Task ApplyScheduleAsync(Project project, MonitoredPage page, bool dueNow, CancellationToken ct, bool moduleEnabled = true)
    {
        var now = clock.GetUtcNow();
        var interval = moduleEnabled ? IntervalFor(project, page) : 0;

        var last = await db.Set<PageScheduleSegment>().Where(s => s.PageId == page.Id)
            .OrderByDescending(s => s.EffectiveFrom).ThenByDescending(s => s.Id).FirstOrDefaultAsync(ct);
        var pendingLast = db.ChangeTracker.Entries<PageScheduleSegment>()
            .Where(e => e.State == EntityState.Added && e.Entity.PageId == page.Id).Select(e => e.Entity).LastOrDefault();
        if ((pendingLast ?? last)?.IntervalSeconds != interval)
            db.Add(new PageScheduleSegment { PageId = page.Id, EffectiveFrom = now, IntervalSeconds = interval });

        var job = await db.Jobs.FirstOrDefaultAsync(j => j.ProjectId == project.Id && j.Module == Modules.PageMonitoring
                                                         && j.CheckType == CheckTypes.PageProbe && j.ResourceId == page.Id, ct)
                  ?? db.ChangeTracker.Entries<ScheduledJob>().Select(e => e.Entity)
                      .FirstOrDefault(j => j.ResourceId == page.Id && j.CheckType == CheckTypes.PageProbe);
        if (job is null)
        {
            job = new ScheduledJob { ProjectId = project.Id, Module = Modules.PageMonitoring, CheckType = CheckTypes.PageProbe, ResourceId = page.Id };
            db.Jobs.Add(job);
        }

        if (interval == 0)
        {
            job.Paused = true;
            return;
        }

        var next = ScheduleMath.NextSlot(page.Id, interval, now);
        var wasPaused = job.Paused;
        job.Paused = false;
        job.NextScheduledAt = next;
        if (dueNow)
        {
            job.DueAt = now;
            job.PendingTrigger = JobTrigger.Scheduled;
        }
        else if (wasPaused || job.PendingTrigger == JobTrigger.Scheduled || job.DueAt > next || job.DueAt == default)
        {
            job.DueAt = next;
            job.PendingTrigger = JobTrigger.Scheduled;
        }
    }

    public async Task<(MonitoredPage? Page, string? Error)> AddManualPageAsync(Project project, string rawUrl, PagePriority priority,
        string actor, CancellationToken ct)
    {
        var url = UrlNormalizer.Normalize(rawUrl, new Uri(project.BaseUrl));
        if (url is null) return (null, "Enter an http or https URL.");
        if (!SafeProbeClient.ApprovedHosts(project).Contains(UrlNormalizer.HostOf(url)))
            return (null, $"{UrlNormalizer.HostOf(url)} is not an approved host for this project. Add it under project settings first.");

        var page = await db.Set<MonitoredPage>().FirstOrDefaultAsync(p => p.ProjectId == project.Id && p.Url == url, ct);
        if (page is null)
        {
            page = new MonitoredPage { ProjectId = project.Id, Url = url, Origin = PageOrigin.Manual, Priority = priority, FirstSeenAt = clock.GetUtcNow() };
            db.Add(page);
        }
        else
        {
            page.Status = PageStatus.Active;
            page.Priority = priority;
        }
        await ApplyScheduleAsync(project, page, dueNow: true, ct);
        audit.Add(db, "page.add", "ok", actor, projectId: project.Id, detail: url);
        await db.SaveChangesAsync(ct);
        signal.Wake();
        return (page, null);
    }

    public async Task UpdatePageAsync(Project project, MonitoredPage page, PagePriority priority, int? intervalOverride,
        string? expectedText, string actor, CancellationToken ct)
    {
        page.Priority = priority;
        page.IntervalOverrideSeconds = intervalOverride is null ? null
            : Math.Clamp(intervalOverride.Value, ProjectSchedule.MinIntervalSeconds, ProjectSchedule.MaxIntervalSeconds);
        page.ExpectedText = string.IsNullOrWhiteSpace(expectedText) ? null : expectedText.Trim();
        await ApplyScheduleAsync(project, page, dueNow: false, ct);
        audit.Add(db, "page.update", "ok", actor, projectId: project.Id, detail: page.Url);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Exclude or archive stops checks and keeps all history; restore resumes from a new due time.</summary>
    public async Task SetStatusAsync(Project project, MonitoredPage page, PageStatus status, string actor, CancellationToken ct)
    {
        page.Status = status;
        await ApplyScheduleAsync(project, page, dueNow: false, ct);
        audit.Add(db, "page.status", status.ToString().ToLowerInvariant(), actor, projectId: project.Id, detail: page.Url);
        await db.SaveChangesAsync(ct);
        signal.Wake();
    }

    /// <summary>Requests per minute the project's schedule would need at the given intervals.</summary>
    public async Task<double> RequiredRequestsPerMinuteAsync(Project project, ProjectSchedule proposed, CancellationToken ct)
    {
        var pages = await db.Set<MonitoredPage>().AsNoTracking()
            .Where(p => p.ProjectId == project.Id && p.Status == PageStatus.Active)
            .Select(p => new { p.Priority, p.IntervalOverrideSeconds }).ToListAsync(ct);
        return pages.Sum(p => 60.0 / (p.IntervalOverrideSeconds ?? p.Priority switch
        {
            PagePriority.Critical => proposed.CriticalIntervalSeconds,
            PagePriority.Low => proposed.LowIntervalSeconds,
            _ => proposed.NormalIntervalSeconds,
        }));
    }

    public async Task<string?> UpdateScheduleAsync(Project project, ProjectSchedule proposed, string actor, CancellationToken ct)
    {
        int[] intervals = [proposed.CriticalIntervalSeconds, proposed.NormalIntervalSeconds, proposed.LowIntervalSeconds];
        if (intervals.Any(i => i < ProjectSchedule.MinIntervalSeconds || i > ProjectSchedule.MaxIntervalSeconds))
            return "Intervals must be between 1 minute and 24 hours.";
        if (proposed.TimeoutSeconds < 1 || proposed.TimeoutSeconds >= intervals.Min())
            return "The timeout must be at least 1 second and shorter than the shortest interval.";
        if (proposed.MaxRequestsPerMinute < 1) return "The request-rate limit must be at least 1 per minute.";
        var needed = await RequiredRequestsPerMinuteAsync(project, proposed, ct);
        if (needed > proposed.MaxRequestsPerMinute)
            return $"This schedule needs about {needed:0.#} requests per minute, above the project's limit of {proposed.MaxRequestsPerMinute}. " +
                   "Lengthen intervals or raise the limit.";

        project.Schedule = proposed;
        db.Projects.Update(project);
        var pages = await db.Set<MonitoredPage>().Where(p => p.ProjectId == project.Id && p.Status == PageStatus.Active).ToListAsync(ct);
        foreach (var page in pages) await ApplyScheduleAsync(project, page, dueNow: false, ct);
        audit.Add(db, "project.schedule", "ok", actor, projectId: project.Id,
            detail: $"critical {proposed.CriticalIntervalSeconds}s, normal {proposed.NormalIntervalSeconds}s, low {proposed.LowIntervalSeconds}s, ~{needed:0.#} req/min");
        await db.SaveChangesAsync(ct);
        signal.Wake();
        return null;
    }
}

/// <summary>Enabling Page Monitoring creates the root page and a discovery job; disabling stops future checks only.</summary>
public sealed class PageMonitoringLifecycle(PageService pages, TimeProvider clock) : IModuleLifecycle
{
    public string Module => Modules.PageMonitoring;

    public async Task OnEnabledAsync(AppDbContext db, Project project, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var rootUrl = UrlNormalizer.Normalize(project.BaseUrl)!;
        var root = await db.Set<MonitoredPage>().FirstOrDefaultAsync(p => p.ProjectId == project.Id && p.Url == rootUrl, ct);
        if (root is null)
        {
            root = new MonitoredPage { ProjectId = project.Id, Url = rootUrl, Origin = PageOrigin.Root, Priority = PagePriority.Critical, FirstSeenAt = now };
            db.Add(root);
        }

        var discovery = await db.Jobs.FirstOrDefaultAsync(j => j.ProjectId == project.Id && j.Module == Module
                                                               && j.CheckType == CheckTypes.Discovery && j.ResourceId == null, ct);
        if (discovery is null)
        {
            discovery = new ScheduledJob { ProjectId = project.Id, Module = Module, CheckType = CheckTypes.Discovery };
            db.Jobs.Add(discovery);
        }
        discovery.Paused = false;
        discovery.DueAt = now;
        discovery.NextScheduledAt = now.AddHours(project.Schedule.RediscoveryIntervalHours);
        discovery.PendingTrigger = JobTrigger.Scheduled;

        var active = await db.Set<MonitoredPage>().Where(p => p.ProjectId == project.Id && p.Status == PageStatus.Active).ToListAsync(ct);
        if (!active.Contains(root)) active.Add(root);
        foreach (var page in active)
            await pages.ApplyScheduleAsync(project, page, dueNow: page == root, ct);
    }

    public async Task OnDisabledAsync(AppDbContext db, Project project, CancellationToken ct)
    {
        // Page jobs are paused and coverage stops expecting checks from now. Anything already queued
        // (including the discovery job) is skipped by the worker's enablement check at dispatch.
        var active = await db.Set<MonitoredPage>().Where(p => p.ProjectId == project.Id && p.Status == PageStatus.Active).ToListAsync(ct);
        foreach (var page in active)
            await pages.ApplyScheduleAsync(project, page, dueNow: false, ct, moduleEnabled: false);
    }
}
