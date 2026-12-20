using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using ProjectMonitor.Core.Data;
using ProjectMonitor.Core.Incidents;
using ProjectMonitor.Core.Projects;
using ProjectMonitor.Core.Scheduling;
using ProjectMonitor.Features.PageMonitoring.Discovery;
using ProjectMonitor.Features.PageMonitoring.Domain;

namespace ProjectMonitor.Features.PageMonitoring.Probing;

/// <summary>
/// Probes one page, stores the observation, evaluates the consecutive-failure policy and schedules the
/// next run (fast re-check after a failure). Everything commits in one transaction with the lease release.
/// </summary>
public sealed class PageProbeHandler(
    AppDbContext db,
    SafeProbeClient client,
    IncidentService incidents,
    TimeProvider clock,
    ILogger<PageProbeHandler> log) : IJobHandler
{
    public async Task RunAsync(JobContext job, CancellationToken ct)
    {
        var page = await db.Set<MonitoredPage>().FirstOrDefaultAsync(p => p.Id == job.Job.ResourceId, ct);
        var project = await db.Projects.AsNoTracking().FirstAsync(p => p.Id == job.Job.ProjectId, ct);
        if (page is null || page.Status != PageStatus.Active)
        {
            await job.PauseAsync(db, "skipped: page not active", ct);
            return;
        }

        var sampleAt = clock.GetUtcNow();
        var result = await client.ProbeAsync(new ProbeRequest(page.Url, project, ReadBody: page.ExpectedText is not null), ct);

        var outcome = result.Outcome;
        bool? contentMatched = null;
        if (outcome == CheckOutcome.Success && page.ExpectedText is not null)
        {
            contentMatched = result.Body?.Contains(page.ExpectedText, StringComparison.Ordinal) == true;
            if (contentMatched == false) outcome = CheckOutcome.ContentMismatch;
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        db.Add(new PageObservation
        {
            RunId = RunIdFor(job),
            PageId = page.Id,
            ProjectId = project.Id,
            At = sampleAt,
            Trigger = job.Trigger,
            Outcome = outcome,
            StatusCode = result.StatusCode,
            RedirectTo = result.FinalUrl,
            TtfbMs = result.TtfbMs,
            TotalMs = result.TotalMs,
            ProbeId = client.ProbeId,
            Error = outcome == CheckOutcome.ContentMismatch ? "expected text not found" : result.Error,
            ContentMatched = contentMatched,
        });

        var previousFailures = page.ConsecutiveFailures;
        page.LastCheckedAt = sampleAt;
        page.LastOutcome = outcome;
        page.LastStatusCode = result.StatusCode;
        var threshold = Math.Max(1, project.Incidents.ConsecutiveFailures);

        if (outcome.IsFailure())
        {
            page.ConsecutiveFailures++;
            page.FailingSince ??= sampleAt;
            if (page.ConsecutiveFailures >= threshold)
                await incidents.RecordFailureAsync(db, Signal(project, page, outcome, result, sampleAt), ct);
        }
        else
        {
            page.ConsecutiveFailures = 0;
            page.FailingSince = null;
            page.LastSuccessAt = sampleAt;
            if (previousFailures > 0)
                await incidents.RecordRecoveryAsync(db, project.Id, page.Id, sampleAt, ct);
        }
        await db.SaveChangesAsync(ct);

        // Next run: regular slots never move; a failure below the threshold is re-checked quickly.
        var now = clock.GetUtcNow();
        var interval = PageService.IntervalFor(project, page);
        var nextScheduled = job.Job.NextScheduledAt > now ? job.Job.NextScheduledAt : ScheduleMath.NextSlot(page.Id, interval, now);
        var due = nextScheduled;
        var nextTrigger = JobTrigger.Scheduled;
        if (outcome.IsFailure() && page.ConsecutiveFailures < threshold)
        {
            var recheck = now.AddSeconds(Math.Max(5, project.Schedule.RecheckDelaySeconds));
            if (recheck < nextScheduled)
            {
                due = recheck;
                nextTrigger = JobTrigger.Recheck;
            }
        }

        if (!await job.CompleteAsync(db, nextScheduled, due, nextTrigger, outcome.ToString(), ct))
        {
            await tx.RollbackAsync(ct);
            log.LogWarning("Probe of page {Page} lost its lease; result discarded", page.Id);
            return;
        }
        await tx.CommitAsync(ct);
    }

    /// <summary>Same job + lease always yields the same run ID, so a retried write cannot duplicate.</summary>
    private static Guid RunIdFor(JobContext job)
    {
        Span<byte> input = stackalloc byte[32];
        job.Job.Id.TryWriteBytes(input[..16]);
        job.LeaseId.TryWriteBytes(input[16..]);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(input, hash);
        return new Guid(hash[..16]);
    }

    private static FailureSignal Signal(Project project, MonitoredPage page, CheckOutcome outcome, ProbeResult r, DateTimeOffset at)
    {
        var path = UrlNormalizer.DisplayPath(page.Url);
        var host = UrlNormalizer.HostOf(page.Url);
        var timeout = project.Schedule.TimeoutSeconds;
        var (cause, title, observed, expected) = outcome switch
        {
            CheckOutcome.NetworkError => ($"unreachable:{host}", $"{host} unreachable", r.Error ?? "network error", "host reachable"),
            CheckOutcome.Timeout => ($"page:{page.Id}", $"{path} timing out", $"no complete response within {timeout} s", $"response within {timeout} s"),
            CheckOutcome.ContentMismatch => ($"page:{page.Id}", $"{path} missing expected content", "expected text not found", $"contains \"{page.ExpectedText}\""),
            CheckOutcome.Blocked => ($"page:{page.Id}", $"{path} probe blocked", r.Error ?? "blocked", "approved host and public address"),
            _ => ($"page:{page.Id}", $"{path} returns HTTP {r.StatusCode}", $"HTTP {r.StatusCode}", "HTTP 2xx or 3xx"),
        };
        return new FailureSignal(project.Id, Modules.PageMonitoring, cause, title, page.Id, page.Url, observed, expected, at,
            page.LastSuccessAt, page.FailingSince ?? at, page.ConsecutiveFailures);
    }
}
