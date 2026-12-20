using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using ProjectMonitor.Core.Data;
using ProjectMonitor.Core.Scheduling;
using ProjectMonitor.Features.PageMonitoring.Domain;
using ProjectMonitor.Features.PageMonitoring.Queries;

namespace ProjectMonitor.Tests.Integration;

/// <summary>Latency, availability and coverage on a dataset whose answers are computed by hand.</summary>
[Collection("pg")]
public class StatsTests(PostgresServer pg)
{
    private static readonly DateTimeOffset T = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Seven_day_figures_match_hand_computed_values()
    {
        await using var app = new TestApp(await pg.CreateDatabaseAsync(), new FakeTimeProvider(T));
        var project = await MonitoringLoopTests.RegisterAsync(app, new Uri("https://stats.test/"));
        var a = new MonitoredPage { ProjectId = project.Id, Url = "https://stats.test/a", FirstSeenAt = T.AddDays(-30) };
        var b = new MonitoredPage { ProjectId = project.Id, Url = "https://stats.test/b", FirstSeenAt = T.AddDays(-2) };

        await using (var scope = app.Scope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.AddRange(a, b);
            // A: every 5 min, excluded for one day (T−3d … T−2d), then every 5 min again. B: no schedule rows.
            db.AddRange(
                new PageScheduleSegment { PageId = a.Id, EffectiveFrom = T.AddDays(-30), IntervalSeconds = 300 },
                new PageScheduleSegment { PageId = a.Id, EffectiveFrom = T.AddDays(-3), IntervalSeconds = 0 },
                new PageScheduleSegment { PageId = a.Id, EffectiveFrom = T.AddDays(-2), IntervalSeconds = 300 });

            void Obs(MonitoredPage p, DateTimeOffset at, CheckOutcome outcome, int? ms, JobTrigger trigger = JobTrigger.Scheduled) =>
                db.Add(new PageObservation
                {
                    RunId = Guid.NewGuid(), PageId = p.Id, ProjectId = project.Id, At = at, Trigger = trigger, Outcome = outcome,
                    StatusCode = outcome == CheckOutcome.Success ? 200 : outcome == CheckOutcome.HttpError ? 503 : null,
                    TotalMs = ms, TtfbMs = ms / 2, ProbeId = "test",
                });

            // Current period [T−7d, T): successes 100…1000 ms, plus 10 000 ms exactly at the start boundary (included).
            for (var i = 1; i <= 10; i++) Obs(a, T.AddDays(-6).AddHours(i), CheckOutcome.Success, i * 100);
            Obs(a, T.AddDays(-7), CheckOutcome.Success, 10_000);
            Obs(a, T.AddDays(-5), CheckOutcome.Timeout, null);
            Obs(a, T.AddDays(-5).AddMinutes(5), CheckOutcome.Timeout, null);
            Obs(a, T.AddDays(-4), CheckOutcome.HttpError, 50);
            Obs(a, T.AddDays(-4).AddSeconds(30), CheckOutcome.Success, 5_000, JobTrigger.Recheck);   // not in latency
            Obs(a, T.AddDays(-1), CheckOutcome.Success, 7_000, JobTrigger.Manual);                   // not in latency
            Obs(a, T, CheckOutcome.Success, 99_999);                                                 // end is exclusive

            // Previous period [T−14d, T−7d): 100…500 ms; one sample one second before it starts is outside.
            for (var i = 1; i <= 5; i++) Obs(a, T.AddDays(-13).AddHours(i), CheckOutcome.Success, i * 100);
            Obs(a, T.AddDays(-14).AddSeconds(-1), CheckOutcome.Success, 88_888);

            // B has samples only in the current period, so it is not part of the comparable cohort.
            Obs(b, T.AddDays(-1), CheckOutcome.Success, 2_000);
            Obs(b, T.AddDays(-1).AddMinutes(5), CheckOutcome.Success, 3_000);
            await db.SaveChangesAsync();
        }

        await using var s = app.Scope();
        var stats = s.ServiceProvider.GetRequiredService<PageStatsQuery>();
        var rows = await stats.PagesAsync(project.Id, 7, includeInactive: false, CancellationToken.None);
        var ra = rows.Single(r => r.PageId == a.Id);

        // percentile_cont over 11 values {100…1000, 10000}: median = 600; p95 at rank 9.5 = 1000 + 0.5 × 9000.
        Assert.Equal(14, ra.Current.Scheduled);
        Assert.Equal(11, ra.Current.Successful);
        Assert.Equal(3, ra.Current.Failures);
        Assert.Equal(2, ra.Current.Timeouts);
        Assert.Equal(2, ra.Current.OtherSamples);
        Assert.Equal(600, ra.Current.MedianMs!.Value, 6);
        Assert.Equal(5_500, ra.Current.P95Ms!.Value, 6);
        Assert.Equal(11.0 / 14, ra.Current.Availability!.Value, 9);
        // Expected at 5 min: 4 days before the exclusion + 2 days after = 6 × 288 = 1728.
        Assert.Equal(1728, ra.Current.Expected);
        Assert.Equal(14.0 / 1728, ra.Current.Coverage!.Value, 9);

        // Previous {100…500}: median 300; p95 at rank 3.8 = 400 + 0.8 × 100.
        Assert.Equal(5, ra.Previous.Scheduled);
        Assert.Equal(300, ra.Previous.MedianMs!.Value, 6);
        Assert.Equal(480, ra.Previous.P95Ms!.Value, 6);
        Assert.Equal(2016, ra.Previous.Expected);
        Assert.Equal((5_500 - 480) / 480.0, ra.P95ChangePct!.Value, 9);

        var rb = rows.Single(r => r.PageId == b.Id);
        Assert.Null(rb.Previous.P95Ms);
        Assert.Null(rb.P95ChangePct);              // "no baseline", never a fake 0 %
        Assert.Null(rb.Current.Coverage);          // nothing was expected (no schedule)

        var summary = await stats.ProjectAsync(project.Id, 7, null, "UTC", CancellationToken.None);
        Assert.Equal(1, summary.CohortPages);
        Assert.Equal(5_500, summary.P95Ms!.Value, 6);
        Assert.Equal(480, summary.PreviousP95Ms!.Value, 6);
        Assert.Equal(16, summary.ScheduledChecks);
        Assert.Equal(13.0 / 16, summary.Availability!.Value, 9);
        Assert.Equal(16.0 / 1728, summary.Coverage!.Value, 9);
        Assert.Equal(11, summary.CurrentTrend.Sum(p => p.Samples));
        Assert.Equal(5, summary.PreviousTrend.Sum(p => p.Samples));
    }

    [Fact]
    public async Task Young_project_shows_its_current_trend_without_a_comparison()
    {
        await using var app = new TestApp(await pg.CreateDatabaseAsync(), new FakeTimeProvider(T));
        var project = await MonitoringLoopTests.RegisterAsync(app, new Uri("https://young.test/"));
        var page = new MonitoredPage { ProjectId = project.Id, Url = "https://young.test/new", FirstSeenAt = T.AddDays(-2) };
        await using (var scope = app.Scope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Add(page);
            foreach (var (h, ms) in new[] { (1, 100), (2, 200), (30, 300) })
                db.Add(new PageObservation
                {
                    RunId = Guid.NewGuid(), PageId = page.Id, ProjectId = project.Id, At = T.AddDays(-2).AddHours(h),
                    Trigger = JobTrigger.Scheduled, Outcome = CheckOutcome.Success, StatusCode = 200, TotalMs = ms, ProbeId = "test",
                });
            await db.SaveChangesAsync();
        }

        await using var s = app.Scope();
        var summary = await s.ServiceProvider.GetRequiredService<PageStatsQuery>().ProjectAsync(project.Id, 30, null, "UTC", CancellationToken.None);
        Assert.False(summary.HasBaseline);
        Assert.Equal(1, summary.CohortPages);
        Assert.Equal(200, summary.MedianMs!.Value, 6);
        Assert.Null(summary.PreviousP95Ms);
        Assert.Null(summary.P95ChangePct);
        Assert.Equal(2, summary.CurrentTrend.Count);    // two calendar days with samples
        Assert.Empty(summary.PreviousTrend);
    }

    [Fact]
    public async Task Sixty_day_range_compares_against_the_sixty_days_before()
    {
        await using var app = new TestApp(await pg.CreateDatabaseAsync(), new FakeTimeProvider(T));
        var project = await MonitoringLoopTests.RegisterAsync(app, new Uri("https://stats.test/"));
        var page = new MonitoredPage { ProjectId = project.Id, Url = "https://stats.test/home", FirstSeenAt = T.AddDays(-120) };
        await using (var scope = app.Scope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Add(page);
            db.Add(new PageScheduleSegment { PageId = page.Id, EffectiveFrom = T.AddDays(-120), IntervalSeconds = 3600 });
            for (var h = 0; h < 120 * 24; h++)
            {
                var at = T.AddDays(-120).AddHours(h);
                db.Add(new PageObservation
                {
                    RunId = Guid.NewGuid(), PageId = page.Id, ProjectId = project.Id, At = at, Trigger = JobTrigger.Scheduled,
                    Outcome = CheckOutcome.Success, StatusCode = 200, TotalMs = at < T.AddDays(-60) ? 200 : 300, ProbeId = "test",
                });
            }
            await db.SaveChangesAsync();
        }

        await using var s = app.Scope();
        var row = (await s.ServiceProvider.GetRequiredService<PageStatsQuery>().PagesAsync(project.Id, 60, false, CancellationToken.None)).Single(r => r.PageId == page.Id);
        Assert.Equal(60 * 24, row.Current.Scheduled);
        Assert.Equal(60 * 24, row.Previous.Scheduled);
        Assert.Equal(300, row.Current.P95Ms!.Value, 6);
        Assert.Equal(200, row.Previous.P95Ms!.Value, 6);
        Assert.Equal(0.5, row.P95ChangePct!.Value, 9);
        Assert.Equal(1.0, row.Current.Coverage!.Value, 9);
    }
}
