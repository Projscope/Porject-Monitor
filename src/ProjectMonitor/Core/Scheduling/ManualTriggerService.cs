using Microsoft.EntityFrameworkCore;
using ProjectMonitor.Core.Data;
using ProjectMonitor.Core.Security;

namespace ProjectMonitor.Core.Scheduling;

public enum ManualRequestOutcome { Queued, Merged, RateLimited, Refused }

public sealed record ManualRequestResult(ManualRequestOutcome Outcome, string Message, DateTimeOffset? RetryAt = null);

/// <summary>
/// "Check now": requests work from the worker without doing it. Sets the job due now (persisted, so it
/// survives restarts), merges into work that is already due or running, rate-limits, audits and wakes
/// the worker. Callers must have checked project authorization.
/// </summary>
public sealed class ManualTriggerService(AppDbContext db, AuditLog audit, WorkerSignal signal, TimeProvider clock)
{
    public static readonly TimeSpan PerResourceLimit = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan PerProjectLimit = TimeSpan.FromMinutes(5);

    public async Task<ManualRequestResult> RequestAsync(Guid projectId, string module, string checkType, Guid? resourceId,
        string actor, CancellationToken ct, TimeSpan? limit = null)
    {
        var now = clock.GetUtcNow();
        var job = await db.Jobs.FirstOrDefaultAsync(j => j.ProjectId == projectId && j.Module == module
                                                         && j.CheckType == checkType && j.ResourceId == resourceId, ct);
        var target = $"{module}/{checkType}" + (resourceId is null ? "" : $"/{resourceId}");
        ManualRequestResult result;

        var moduleEnabled = await db.ProjectModules.AnyAsync(m => m.ProjectId == projectId && m.Module == module && m.Enabled, ct);
        if (job is null || job.Paused || !moduleEnabled)
            result = new(ManualRequestOutcome.Refused, "This check is not active (module disabled, or page excluded or archived).");
        else if (job.LastManualRequestAt is { } last && now - last < (limit ?? PerResourceLimit))
            result = new(ManualRequestOutcome.RateLimited, "A check was requested moments ago. Try again shortly.", last + (limit ?? PerResourceLimit));
        else if (job.LeaseId is not null && job.LeaseExpiresAt > now)
            result = new(ManualRequestOutcome.Merged, "A check is already running; its result will appear shortly.");
        else if (job.DueAt <= now)
            result = new(ManualRequestOutcome.Merged, "A check is already queued.");
        else
        {
            job.DueAt = now;
            job.PendingTrigger = JobTrigger.Manual;
            job.RequestedBy = actor;
            job.RequestedAt = now;
            result = new(ManualRequestOutcome.Queued, "Check queued.");
        }

        if (job is not null && result.Outcome is ManualRequestOutcome.Queued or ManualRequestOutcome.Merged)
            job.LastManualRequestAt = now;

        audit.Add(db, "manual-check", result.Outcome.ToString().ToLowerInvariant(), actor, projectId: projectId, detail: target);
        await db.SaveChangesAsync(ct);
        if (result.Outcome == ManualRequestOutcome.Queued) signal.Wake();
        return result;
    }

    /// <summary>"Check all" / "Rediscover now": limited to once per <see cref="PerProjectLimit"/> per project and action.</summary>
    public async Task<ManualRequestResult?> CheckProjectLimitAsync(Guid projectId, string action, CancellationToken ct)
    {
        var since = clock.GetUtcNow() - PerProjectLimit;
        var last = await db.Audit.Where(a => a.ProjectId == projectId && a.Action == action && a.Outcome == "queued" && a.At > since)
            .OrderByDescending(a => a.At).Select(a => (DateTimeOffset?)a.At).FirstOrDefaultAsync(ct);
        return last is null ? null : new(ManualRequestOutcome.RateLimited,
            "This was requested in the last 5 minutes. Try again later.", last + PerProjectLimit);
    }
}
