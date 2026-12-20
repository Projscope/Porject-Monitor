using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ProjectMonitor.Core.Data;
using ProjectMonitor.Core.Incidents;
using ProjectMonitor.Core.Notifications;

namespace ProjectMonitor.Core.Scheduling;

public sealed class WorkerOptions
{
    public int MaxConcurrency { get; set; } = 8;
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(2);
    public TimeSpan ProbeLease { get; set; } = TimeSpan.FromMinutes(2);
    public TimeSpan DiscoveryLease { get; set; } = TimeSpan.FromMinutes(30);
    public TimeSpan DeliveryInterval { get; set; } = TimeSpan.FromSeconds(2);
    public TimeSpan ReminderInterval { get; set; } = TimeSpan.FromSeconds(30);
    /// <summary>Set false in tests that drive jobs directly.</summary>
    public bool Enabled { get; set; } = true;
}

/// <summary>
/// The one scheduling worker. Claims due jobs from PostgreSQL with expiring leases, checks module
/// enablement, resolves one handler per job in its own DI scope. A second loop in the same service delivers
/// the notification outbox and queues incident reminders, so slow channels never delay checks.
/// </summary>
public sealed class MonitoringWorker(
    IServiceScopeFactory scopes,
    JobHandlerRegistry registry,
    OutboxDispatcher dispatcher,
    WorkerSignal signal,
    TimeProvider clock,
    IOptions<WorkerOptions> options,
    ILogger<MonitoringWorker> log) : BackgroundService
{
    private readonly WorkerOptions _opt = options.Value;
    private readonly string _instance = $"{Environment.MachineName}/{Environment.ProcessId}";

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (!_opt.Enabled) return;
        await Task.Yield();
        await RecoverLeasesAsync(stop);

        var delivery = DeliveryLoopAsync(stop);
        var running = new List<Task>();
        while (!stop.IsCancellationRequested)
        {
            try
            {
                running.RemoveAll(t => t.IsCompleted);
                var free = _opt.MaxConcurrency - running.Count;
                var claimed = free > 0 ? await ClaimAsync(free, stop) : [];
                foreach (var (job, lease) in claimed)
                    running.Add(RunJobAsync(job, lease, stop));

                if (claimed.Count < free || free == 0)
                    await signal.WaitAsync(_opt.PollInterval, stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                log.LogError(ex, "Worker loop failed; retrying");
                await Task.Delay(TimeSpan.FromSeconds(5), clock, stop).ContinueWith(_ => { });
            }
        }

        try { await Task.WhenAll(running.Append(delivery)); } catch { /* in-flight runs were cancelled; leases recover on restart */ }
    }

    private async Task DeliveryLoopAsync(CancellationToken stop)
    {
        await Task.Yield();
        var nextReminders = DateTimeOffset.MinValue;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                if (clock.GetUtcNow() >= nextReminders)
                {
                    await EnqueueRemindersAsync(stop);
                    nextReminders = clock.GetUtcNow() + _opt.ReminderInterval;
                }
                await DeliverOutboxAsync(stop);
                await Task.Delay(_opt.DeliveryInterval, stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                log.LogError("Notification delivery loop failed ({Error}); retrying", ex.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(5), stop).ContinueWith(_ => { });
            }
        }
    }

    /// <summary>
    /// The deployment runs one app process, so any lease present at startup belongs to a process that
    /// died. Releasing them lets interrupted work run again immediately instead of waiting for expiry.
    /// </summary>
    private async Task RecoverLeasesAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var n = await db.Jobs.Where(j => j.LeaseId != null)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.LeaseId, (Guid?)null)
                                      .SetProperty(j => j.LeaseExpiresAt, (DateTimeOffset?)null), ct);
        if (n > 0) log.LogInformation("Released {Count} leases left by a previous process", n);
        log.LogInformation("MonitoringWorker started on {Instance}", _instance);
    }

    /// <summary>Claims every job due now and runs them to completion, once. Integration tests drive the scheduler with this.</summary>
    internal async Task<int> RunDueOnceAsync(CancellationToken ct)
    {
        var claimed = await ClaimAsync(_opt.MaxConcurrency, ct);
        await Task.WhenAll(claimed.Select(c => RunJobAsync(c.Job, c.Lease, ct)));
        await EnqueueRemindersAsync(ct);
        await DeliverOutboxAsync(ct);
        return claimed.Count;
    }

    internal async Task<List<(ScheduledJob Job, Guid Lease)>> ClaimAsync(int max, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = clock.GetUtcNow();
        var lease = Guid.CreateVersion7();
        var probeLease = now + _opt.ProbeLease;
        var discoveryLease = now + _opt.DiscoveryLease;

        var jobs = await db.Jobs.FromSql($"""
            UPDATE core.jobs AS j
               SET lease_id = {lease},
                   lease_expires_at = CASE WHEN j.check_type = 'discovery' THEN {discoveryLease} ELSE {probeLease} END,
                   attempts = j.attempts + 1,
                   last_started_at = {now}
             WHERE j.id IN (
                   SELECT id FROM core.jobs
                    WHERE NOT paused
                      AND due_at <= {now}
                      AND (lease_expires_at IS NULL OR lease_expires_at < {now})
                    ORDER BY due_at
                    LIMIT {max}
                    FOR UPDATE SKIP LOCKED)
            RETURNING j.*
            """).AsNoTracking().ToListAsync(ct);

        return jobs.Select(j => (j, lease)).ToList();
    }

    private async Task RunJobAsync(ScheduledJob job, Guid lease, CancellationToken stop)
    {
        await using var scope = scopes.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AppDbContext>();
        var ctx = new JobContext(job, lease, clock);
        try
        {
            var project = await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == job.ProjectId, stop);
            if (project is null || project.IsDemo)
            {
                await ctx.PauseAsync(db, project is null ? "skipped: project missing" : "skipped: demo project", stop);
                return;
            }

            // Enablement is checked at dispatch time, so a job queued before a module was disabled is skipped.
            var enabled = await db.ProjectModules.AsNoTracking()
                .AnyAsync(m => m.ProjectId == job.ProjectId && m.Module == job.Module && m.Enabled, stop);
            if (!enabled)
            {
                await ctx.PauseAsync(db, "skipped: module disabled", stop);
                log.LogInformation("Skipped {Module}/{CheckType} for project {Project}: module disabled",
                    job.Module, job.CheckType, job.ProjectId);
                return;
            }

            var handlerType = registry.Find(job.Module, job.CheckType);
            if (handlerType is null)
            {
                await ctx.PauseAsync(db, "skipped: no handler registered", stop);
                return;
            }

            var timeout = job.CheckType == CheckTypes.Discovery ? _opt.DiscoveryLease : _opt.ProbeLease;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(stop);
            cts.CancelAfter(timeout - TimeSpan.FromSeconds(10));

            var handler = (IJobHandler)ActivatorUtilities.GetServiceOrCreateInstance(sp, handlerType);
            await handler.RunAsync(ctx, cts.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // Shutdown: the lease is released on the next start and the job runs again.
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Job {Module}/{CheckType} {JobId} failed", job.Module, job.CheckType, job.Id);
            var backoff = TimeSpan.FromSeconds(Math.Min(30 * Math.Pow(2, Math.Max(0, job.Attempts - 1)), 1800));
            await using var s2 = scopes.CreateAsyncScope();
            var db2 = s2.ServiceProvider.GetRequiredService<AppDbContext>();
            await db2.Jobs.Where(j => j.Id == job.Id && j.LeaseId == lease)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(j => j.LeaseId, (Guid?)null)
                    .SetProperty(j => j.LeaseExpiresAt, (DateTimeOffset?)null)
                    .SetProperty(j => j.DueAt, clock.GetUtcNow() + backoff)
                    .SetProperty(j => j.LastFinishedAt, clock.GetUtcNow())
                    .SetProperty(j => j.LastOutcome, "error: " + ex.GetType().Name), CancellationToken.None);
        }
    }

    internal Task<int> DeliverOutboxAsync(CancellationToken ct) => dispatcher.DeliverDueAsync(ct);

    private async Task EnqueueRemindersAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await scope.ServiceProvider.GetRequiredService<IncidentService>().EnqueueRemindersAsync(db, ct);
    }
}
