using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ProjectMonitor.Core.Data;
using ProjectMonitor.Core.Scheduling;
using ProjectMonitor.Features.PageMonitoring;
using ProjectMonitor.Features.PageMonitoring.Domain;

namespace ProjectMonitor.Tests.Integration;

[Collection("pg")]
public class SchedulerTests(PostgresServer pg)
{
    [Fact]
    public async Task Concurrent_claims_never_share_a_job_and_expired_leases_are_reclaimed()
    {
        await using var app = new TestApp(await pg.CreateDatabaseAsync());
        var project = await MonitoringLoopTests.RegisterAsync(app, new Uri("https://claims.test/"));
        var now = app.Clock.GetUtcNow();
        await using (var scope = app.Scope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            for (var i = 0; i < 40; i++)
                db.Jobs.Add(new ScheduledJob
                {
                    ProjectId = project.Id, Module = "not-enabled", CheckType = "noop", ResourceId = Guid.NewGuid(),
                    DueAt = now.AddMinutes(-1), NextScheduledAt = now.AddMinutes(-1),
                });
            await db.SaveChangesAsync();
        }

        var due = await app.WithDbAsync(db => db.Jobs.Where(j => j.DueAt <= now).Select(j => new { j.Id, j.CheckType }).ToListAsync());
        var worker = app.Worker;
        var batches = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => worker.ClaimAsync(10, CancellationToken.None))));
        var claimed = batches.SelectMany(b => b).Select(c => c.Job.Id).ToList();
        Assert.Equal(due.Count, claimed.Count);                            // 40 test jobs + the project's own due jobs, each once
        Assert.Equal(claimed.Count, claimed.Distinct().Count());           // FOR UPDATE SKIP LOCKED: no job twice

        Assert.Empty(await worker.ClaimAsync(100, CancellationToken.None)); // leased jobs are not due

        app.Clock.Advance(TimeSpan.FromMinutes(3));                         // probe-type leases (2 min) expire; discovery (30 min) does not
        var reclaimed = await worker.ClaimAsync(100, CancellationToken.None);
        Assert.Equal(due.Count(j => j.CheckType != CheckTypes.Discovery), reclaimed.Count);
        Assert.All(reclaimed, r => Assert.Equal(2, r.Job.Attempts));
    }

    [Fact]
    public async Task Jobs_of_a_disabled_module_are_skipped_at_dispatch()
    {
        await using var app = new TestApp(await pg.CreateDatabaseAsync());
        var project = await MonitoringLoopTests.RegisterAsync(app, new Uri("https://skip.test/"));
        var now = app.Clock.GetUtcNow();
        Guid id;
        await using (var scope = app.Scope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var job = new ScheduledJob { ProjectId = project.Id, Module = "not-enabled", CheckType = "noop", DueAt = now, NextScheduledAt = now };
            db.Jobs.Add(job);
            // Disable page monitoring after its discovery job was queued.
            var module = await db.ProjectModules.SingleAsync(m => m.ProjectId == project.Id);
            module.Enabled = false;
            await db.SaveChangesAsync();
            id = job.Id;
        }

        await app.Worker.RunDueOnceAsync(CancellationToken.None);
        var jobs = await app.WithDbAsync(db => db.Jobs.AsNoTracking().Where(j => j.ProjectId == project.Id).ToListAsync());
        Assert.All(jobs, j => Assert.True(j.Paused));
        Assert.All(jobs, j => Assert.Equal("skipped: module disabled", j.LastOutcome));
        Assert.Equal(0, await app.WithDbAsync(db => db.Set<DiscoveryRun>().CountAsync()));
    }

    [Fact]
    public async Task Check_now_queues_merges_rate_limits_and_runs_as_manual()
    {
        await using var site = await FixtureSite.StartAsync();
        await using var app = new TestApp(await pg.CreateDatabaseAsync());
        var project = await MonitoringLoopTests.RegisterAsync(app, site.BaseUri, intervalSeconds: 300);
        await app.Worker.RunDueOnceAsync(CancellationToken.None);          // discovery
        await app.Worker.RunDueOnceAsync(CancellationToken.None);          // anything due right after it

        var page = await app.WithDbAsync(db => db.Set<MonitoredPage>().SingleAsync(p => p.ProjectId == project.Id && p.Url.EndsWith("/about.html")));
        async Task<ManualRequestResult> Request()
        {
            await using var scope = app.Scope();
            return await scope.ServiceProvider.GetRequiredService<ManualTriggerService>()
                .RequestAsync(project.Id, "page-monitoring", CheckTypes.PageProbe, page.Id, "tester", CancellationToken.None);
        }
        Task<ScheduledJob> Job() => app.WithDbAsync(db => db.Jobs.AsNoTracking().SingleAsync(j => j.ResourceId == page.Id));

        var before = await Job();
        Assert.True(before.DueAt > app.Clock.GetUtcNow());

        var first = await Request();
        Assert.Equal(ManualRequestOutcome.Queued, first.Outcome);
        var queued = await Job();
        Assert.Equal(app.Clock.GetUtcNow(), queued.DueAt);                // persisted: survives a restart
        Assert.Equal(JobTrigger.Manual, queued.PendingTrigger);
        Assert.Equal(before.NextScheduledAt, queued.NextScheduledAt);     // the regular slot does not move

        var second = await Request();
        Assert.Equal(ManualRequestOutcome.RateLimited, second.Outcome);
        Assert.Equal(app.Clock.GetUtcNow() + ManualTriggerService.PerResourceLimit, second.RetryAt);

        app.Clock.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal(ManualRequestOutcome.Merged, (await Request()).Outcome);   // still queued: merged, not duplicated

        await app.Worker.RunDueOnceAsync(CancellationToken.None);
        var observations = await app.WithDbAsync(db => db.Set<PageObservation>().AsNoTracking().Where(o => o.PageId == page.Id).ToListAsync());
        Assert.Single(observations, o => o.Trigger == JobTrigger.Manual);
        var after = await Job();
        Assert.Equal(JobTrigger.Scheduled, after.PendingTrigger);
        Assert.Equal(before.NextScheduledAt, after.DueAt);

        // An excluded page cannot be checked on demand.
        await using (var scope = app.Scope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var tracked = await db.Set<MonitoredPage>().SingleAsync(p => p.Id == page.Id);
            var proj = await db.Projects.SingleAsync(p => p.Id == project.Id);
            await scope.ServiceProvider.GetRequiredService<PageService>().SetStatusAsync(proj, tracked, PageStatus.Excluded, "tester", CancellationToken.None);
        }
        app.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(ManualRequestOutcome.Refused, (await Request()).Outcome);

        var audit = await app.WithDbAsync(db => db.Audit.Where(a => a.Action == "manual-check").Select(a => a.Outcome).ToListAsync());
        Assert.Equal(["queued", "ratelimited", "merged", "refused"], audit);
    }
}
