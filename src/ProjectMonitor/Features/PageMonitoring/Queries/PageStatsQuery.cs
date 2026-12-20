using Microsoft.EntityFrameworkCore;
using ProjectMonitor.Core.Data;
using ProjectMonitor.Core.Scheduling;
using ProjectMonitor.Features.PageMonitoring.Domain;

namespace ProjectMonitor.Features.PageMonitoring.Queries;

public sealed record PeriodStats(
    long Scheduled,
    long Successful,
    long Failures,
    long Timeouts,
    double? MedianMs,
    double? P95Ms,
    double? TtfbP95Ms,
    long Expected,
    long OtherSamples)
{
    /// <summary>Successful scheduled checks ÷ completed scheduled checks. Null without samples.</summary>
    public double? Availability => Scheduled == 0 ? null : (double)Successful / Scheduled;
    /// <summary>Completed scheduled checks ÷ expected checks at the interval in force. Null when nothing was expected.</summary>
    public double? Coverage => Expected == 0 ? null : Math.Min(1.0, (double)Scheduled / Expected);
    public static PeriodStats Empty { get; } = new(0, 0, 0, 0, null, null, null, 0, 0);
}

public sealed record PageLatencyRow(
    Guid PageId,
    string Url,
    PagePriority Priority,
    PageStatus Status,
    bool MissingFromDiscovery,
    CheckOutcome? LastOutcome,
    int? LastStatusCode,
    DateTimeOffset? LastCheckedAt,
    DateTimeOffset? NextDueAt,
    bool CheckRunning,
    bool CheckQueued,
    PeriodStats Current,
    PeriodStats Previous)
{
    public double? P95ChangeMs => Current.P95Ms is { } c && Previous.P95Ms is { } p ? c - p : null;
    /// <summary>Relative p95 change. Null when there is no baseline or the baseline is zero.</summary>
    public double? P95ChangePct => Current.P95Ms is { } c && Previous.P95Ms is { } p && p > 0 ? (c - p) / p : null;
}

public sealed record TrendPoint(DateOnly Day, double? P95Ms, double? MedianMs, long Samples);

public sealed record ProjectLatencySummary(
    PeriodPair Periods,
    int CohortPages,
    double? P95Ms,
    double? PreviousP95Ms,
    double? MedianMs,
    double? Availability,
    long ScheduledChecks,
    double? Coverage,
    IReadOnlyList<TrendPoint> CurrentTrend,
    IReadOnlyList<TrendPoint> PreviousTrend,
    bool SelectedPage,
    bool HasBaseline = true)
{
    public double? P95ChangePct => P95Ms is { } c && PreviousP95Ms is { } p && p > 0 ? (c - p) / p : null;
}

/// <summary>
/// Read-only latency and availability queries shared by the dashboard (and later /api/v1 and /mcp).
///
/// Definitions:
/// - Latency is the total HTML fetch duration (request start → body read, redirects included) of
///   successful <b>scheduled</b> checks. Re-check and manual samples are excluded from latency and availability.
/// - Median and p95 use PostgreSQL percentile_cont (linear interpolation) over the raw observations of
///   the whole period. Daily percentiles are only plotted, never averaged into a period figure.
/// - Project-wide figures pool the samples of a comparable cohort: pages with successful scheduled samples
///   in both periods. Each sample weighs the same, so pages checked more often weigh more.
/// </summary>
public sealed class PageStatsQuery(AppDbContext db, TimeProvider clock)
{
    private sealed class StatsRow
    {
        public Guid PageId { get; set; }
        public int Period { get; set; }
        public long Scheduled { get; set; }
        public long Successful { get; set; }
        public long Failures { get; set; }
        public long Timeouts { get; set; }
        public long OtherSamples { get; set; }
        public double? MedianMs { get; set; }
        public double? P95Ms { get; set; }
        public double? TtfbP95Ms { get; set; }
    }

    private sealed class TrendRow
    {
        public DateTime Day { get; set; }
        public double? P95Ms { get; set; }
        public double? MedianMs { get; set; }
        public long Samples { get; set; }
    }

    private sealed class PooledRow
    {
        public int Period { get; set; }
        public double? P95Ms { get; set; }
        public double? MedianMs { get; set; }
    }

    public async Task<IReadOnlyList<PageLatencyRow>> PagesAsync(Guid projectId, int days, bool includeInactive, CancellationToken ct)
    {
        var periods = Periods.For(days, clock.GetUtcNow());
        var pages = await db.Set<MonitoredPage>().AsNoTracking()
            .Where(p => p.ProjectId == projectId && (includeInactive || p.Status == PageStatus.Active))
            .ToListAsync(ct);
        var stats = await StatsAsync(projectId, periods, ct);
        var expected = await ExpectedChecksAsync(projectId, periods, ct);
        var now = clock.GetUtcNow();
        var jobs = await db.Jobs.AsNoTracking()
            .Where(j => j.ProjectId == projectId && j.CheckType == CheckTypes.PageProbe)
            .Select(j => new { j.ResourceId, j.DueAt, j.Paused, j.LeaseId, j.LeaseExpiresAt })
            .ToDictionaryAsync(j => j.ResourceId!.Value, ct);

        return pages.Select(p =>
        {
            jobs.TryGetValue(p.Id, out var job);
            var running = job?.LeaseId is not null && job.LeaseExpiresAt > now;
            return new PageLatencyRow(p.Id, p.Url, p.Priority, p.Status, p.MissingFromDiscovery, p.LastOutcome, p.LastStatusCode,
                p.LastCheckedAt, job is { Paused: false } ? job.DueAt : null, running,
                job is { Paused: false } && !running && job.DueAt <= now,
                ToStats(stats, p.Id, 1, expected.GetValueOrDefault((p.Id, 1))),
                ToStats(stats, p.Id, 0, expected.GetValueOrDefault((p.Id, 0))));
        }).ToList();
    }

    public async Task<ProjectLatencySummary> ProjectAsync(Guid projectId, int days, Guid? pageId, string timeZone, CancellationToken ct)
    {
        var periods = Periods.For(days, clock.GetUtcNow());
        var stats = await StatsAsync(projectId, periods, ct);
        var expected = await ExpectedChecksAsync(projectId, periods, ct);
        var activeIds = await db.Set<MonitoredPage>().AsNoTracking()
            .Where(p => p.ProjectId == projectId && p.Status == PageStatus.Active).Select(p => p.Id).ToListAsync(ct);

        Guid[] cohort;
        if (pageId is { } single) cohort = [single];
        else
        {
            var withCurrent = stats.Where(s => s.Period == 1 && s.Successful > 0).Select(s => s.PageId).ToHashSet();
            cohort = stats.Where(s => s.Period == 0 && s.Successful > 0 && withCurrent.Contains(s.PageId))
                .Select(s => s.PageId).Where(activeIds.Contains).ToArray();
        }

        // A young project has no previous period yet: show the current trend of every page with data, and no
        // comparison, rather than an empty chart for the first N days.
        var hasBaseline = cohort.Length > 0 || pageId is not null;
        if (!hasBaseline)
            cohort = stats.Where(s => s.Period == 1 && s.Successful > 0).Select(s => s.PageId).Where(activeIds.Contains).ToArray();

        var cur = periods.Current;
        var prev = periods.Previous;
        var pooled = cohort.Length == 0 ? [] : await db.Database.SqlQuery<PooledRow>($"""
            SELECT CASE WHEN at >= {cur.From} THEN 1 ELSE 0 END AS "Period",
                   percentile_cont(0.95) WITHIN GROUP (ORDER BY total_ms) AS "P95Ms",
                   percentile_cont(0.5) WITHIN GROUP (ORDER BY total_ms) AS "MedianMs"
              FROM page_monitoring.observations
             WHERE project_id = {projectId} AND page_id = ANY({cohort})
               AND trigger = 0 AND outcome = 0 AND total_ms IS NOT NULL
               AND at >= {prev.From} AND at < {cur.To}
             GROUP BY 1
            """).ToListAsync(ct);

        var trendIds = cohort;
        var currentTrend = trendIds.Length == 0 ? [] : await TrendAsync(projectId, trendIds, cur, timeZone, ct);
        var previousTrend = trendIds.Length == 0 ? [] : await TrendAsync(projectId, trendIds, prev, timeZone, ct);

        var scope = pageId is { } id ? [id] : activeIds;
        var current = stats.Where(s => s.Period == 1 && scope.Contains(s.PageId)).ToList();
        var scheduled = current.Sum(s => s.Scheduled);
        var successful = current.Sum(s => s.Successful);
        var expectedCurrent = scope.Sum(pid => expected.GetValueOrDefault((pid, 1)));

        return new ProjectLatencySummary(periods, cohort.Length,
            pooled.FirstOrDefault(r => r.Period == 1)?.P95Ms,
            hasBaseline ? pooled.FirstOrDefault(r => r.Period == 0)?.P95Ms : null,
            pooled.FirstOrDefault(r => r.Period == 1)?.MedianMs,
            scheduled == 0 ? null : (double)successful / scheduled,
            scheduled,
            expectedCurrent == 0 ? null : Math.Min(1.0, (double)scheduled / expectedCurrent),
            currentTrend, hasBaseline ? previousTrend : [], pageId is not null, hasBaseline);
    }

    private async Task<List<StatsRow>> StatsAsync(Guid projectId, PeriodPair periods, CancellationToken ct)
    {
        var from = periods.Previous.From;
        var mid = periods.Current.From;
        var to = periods.Current.To;
        return await db.Database.SqlQuery<StatsRow>($"""
            SELECT page_id AS "PageId",
                   CASE WHEN at >= {mid} THEN 1 ELSE 0 END AS "Period",
                   count(*) FILTER (WHERE trigger = 0) AS "Scheduled",
                   count(*) FILTER (WHERE trigger = 0 AND outcome = 0) AS "Successful",
                   count(*) FILTER (WHERE trigger = 0 AND outcome <> 0) AS "Failures",
                   count(*) FILTER (WHERE trigger = 0 AND outcome = 2) AS "Timeouts",
                   count(*) FILTER (WHERE trigger <> 0) AS "OtherSamples",
                   percentile_cont(0.5) WITHIN GROUP (ORDER BY total_ms) FILTER (WHERE trigger = 0 AND outcome = 0) AS "MedianMs",
                   percentile_cont(0.95) WITHIN GROUP (ORDER BY total_ms) FILTER (WHERE trigger = 0 AND outcome = 0) AS "P95Ms",
                   percentile_cont(0.95) WITHIN GROUP (ORDER BY ttfb_ms) FILTER (WHERE trigger = 0 AND outcome = 0) AS "TtfbP95Ms"
              FROM page_monitoring.observations
             WHERE project_id = {projectId} AND at >= {from} AND at < {to}
             GROUP BY 1, 2
            """).ToListAsync(ct);
    }

    private async Task<List<TrendPoint>> TrendAsync(Guid projectId, Guid[] pageIds, Period period, string timeZone, CancellationToken ct)
    {
        var rows = await db.Database.SqlQuery<TrendRow>($"""
            SELECT date_trunc('day', at AT TIME ZONE {timeZone}) AS "Day",
                   percentile_cont(0.95) WITHIN GROUP (ORDER BY total_ms) AS "P95Ms",
                   percentile_cont(0.5) WITHIN GROUP (ORDER BY total_ms) AS "MedianMs",
                   count(*) AS "Samples"
              FROM page_monitoring.observations
             WHERE project_id = {projectId} AND page_id = ANY({pageIds})
               AND trigger = 0 AND outcome = 0 AND total_ms IS NOT NULL
               AND at >= {period.From} AND at < {period.To}
             GROUP BY 1 ORDER BY 1
            """).ToListAsync(ct);
        return rows.Select(r => new TrendPoint(DateOnly.FromDateTime(r.Day), r.P95Ms, r.MedianMs, r.Samples)).ToList();
    }

    /// <summary>Expected scheduled checks per (page, period) from the schedule segments in force.</summary>
    private async Task<Dictionary<(Guid, int), long>> ExpectedChecksAsync(Guid projectId, PeriodPair periods, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var segments = await (from s in db.Set<PageScheduleSegment>().AsNoTracking()
                              join p in db.Set<MonitoredPage>() on s.PageId equals p.Id
                              where p.ProjectId == projectId
                              orderby s.PageId, s.EffectiveFrom, s.Id
                              select new { s.PageId, s.EffectiveFrom, s.IntervalSeconds }).ToListAsync(ct);

        var result = new Dictionary<(Guid, int), long>();
        foreach (var group in segments.GroupBy(s => s.PageId))
        {
            var list = group.ToList();
            foreach (var (period, index) in new[] { (periods.Previous, 0), (periods.Current, 1) })
            {
                var end = period.To < now ? period.To : now;
                double expected = 0;
                for (var i = 0; i < list.Count; i++)
                {
                    if (list[i].IntervalSeconds <= 0) continue;
                    var segFrom = list[i].EffectiveFrom;
                    var segTo = i + 1 < list.Count ? list[i + 1].EffectiveFrom : DateTimeOffset.MaxValue;
                    var from = segFrom > period.From ? segFrom : period.From;
                    var to = segTo < end ? segTo : end;
                    if (to > from) expected += (to - from).TotalSeconds / list[i].IntervalSeconds;
                }
                result[(group.Key, index)] = (long)Math.Floor(expected);
            }
        }
        return result;
    }

    private static PeriodStats ToStats(List<StatsRow> rows, Guid pageId, int period, long expected)
    {
        var r = rows.FirstOrDefault(x => x.PageId == pageId && x.Period == period);
        return r is null
            ? PeriodStats.Empty with { Expected = expected }
            : new PeriodStats(r.Scheduled, r.Successful, r.Failures, r.Timeouts, r.MedianMs, r.P95Ms, r.TtfbP95Ms, expected, r.OtherSamples);
    }
}
