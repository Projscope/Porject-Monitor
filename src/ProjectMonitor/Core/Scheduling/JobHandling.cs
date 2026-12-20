using Microsoft.EntityFrameworkCore;
using ProjectMonitor.Core.Data;

namespace ProjectMonitor.Core.Scheduling;

/// <summary>A module's handler for one check type. Resolved from a DI scope per job.</summary>
public interface IJobHandler
{
    Task RunAsync(JobContext job, CancellationToken ct);
}

public sealed record JobHandlerRegistration(string Module, string CheckType, Type HandlerType);

/// <summary>Handler types by (module, check type), built from the feature registrations in Program.cs.</summary>
public sealed class JobHandlerRegistry(IEnumerable<JobHandlerRegistration> registrations)
{
    private readonly Dictionary<(string Module, string CheckType), Type> _handlers =
        registrations.ToDictionary(r => (r.Module, r.CheckType), r => r.HandlerType);

    public Type? Find(string module, string checkType)
        => _handlers.TryGetValue((module, checkType), out var t) ? t : null;

    public IEnumerable<string> Modules => _handlers.Keys.Select(k => k.Module).Distinct();
}

/// <summary>What a handler sees: the claimed job, its lease and a way to finish it atomically.</summary>
public sealed class JobContext(ScheduledJob job, Guid leaseId, TimeProvider clock)
{
    public ScheduledJob Job { get; } = job;
    public Guid LeaseId { get; } = leaseId;
    /// <summary>The trigger the job was claimed with (scheduled, re-check or manual).</summary>
    public JobTrigger Trigger { get; } = job.PendingTrigger;
    public DateTimeOffset ClaimedAt { get; } = clock.GetUtcNow();

    /// <summary>
    /// Releases the lease and sets the next due time inside the caller's transaction. Returns false when
    /// the lease was lost (expired and re-claimed): the caller must roll back so results stay idempotent.
    /// A manual request that arrived while the job ran is merged into this run.
    /// </summary>
    public async Task<bool> CompleteAsync(AppDbContext db, DateTimeOffset nextScheduledAt, DateTimeOffset dueAt,
        JobTrigger nextTrigger, string outcome, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var rows = await db.Jobs
            .Where(j => j.Id == Job.Id && j.LeaseId == LeaseId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.LeaseId, (Guid?)null)
                .SetProperty(j => j.LeaseExpiresAt, (DateTimeOffset?)null)
                .SetProperty(j => j.Attempts, 0)
                .SetProperty(j => j.NextScheduledAt, nextScheduledAt)
                .SetProperty(j => j.DueAt, dueAt)
                .SetProperty(j => j.PendingTrigger, nextTrigger)
                .SetProperty(j => j.RequestedBy, (string?)null)
                .SetProperty(j => j.RequestedAt, (DateTimeOffset?)null)
                .SetProperty(j => j.LastFinishedAt, now)
                .SetProperty(j => j.LastOutcome, outcome), ct);
        return rows == 1;
    }

    /// <summary>Stops future runs (module disabled, page archived, demo project) without touching history.</summary>
    public async Task PauseAsync(AppDbContext db, string reason, CancellationToken ct)
    {
        await db.Jobs
            .Where(j => j.Id == Job.Id && j.LeaseId == LeaseId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.LeaseId, (Guid?)null)
                .SetProperty(j => j.LeaseExpiresAt, (DateTimeOffset?)null)
                .SetProperty(j => j.Paused, true)
                .SetProperty(j => j.PendingTrigger, JobTrigger.Scheduled)
                .SetProperty(j => j.LastFinishedAt, clock.GetUtcNow())
                .SetProperty(j => j.LastOutcome, reason), ct);
    }
}

/// <summary>Wakes the worker when work is requested, so manual checks start within seconds.</summary>
public sealed class WorkerSignal
{
    private readonly SemaphoreSlim _signal = new(0, 1);

    public void Wake()
    {
        try { _signal.Release(); } catch (SemaphoreFullException) { /* already signalled */ }
    }

    public async Task WaitAsync(TimeSpan timeout, CancellationToken ct)
    {
        try { await _signal.WaitAsync(timeout, ct); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
    }
}
