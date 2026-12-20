using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ProjectMonitor.Core.AiAccess;
using ProjectMonitor.Core.Data;
using ProjectMonitor.Core.Incidents;
using ProjectMonitor.Core.Notifications;
using ProjectMonitor.Core.Projects;
using ProjectMonitor.Core.Security;
using ProjectMonitor.Features.PageMonitoring.Domain;
using ProjectMonitor.Features.PageMonitoring.Queries;

namespace ProjectMonitor.Api;

/// <summary>
/// The read-only operations behind /api/v1 and the /mcp tools. Both transports call these methods and serialize
/// the results with <see cref="AiJson.Options"/>, and the figures come from the same <see cref="PageStatsQuery"/>
/// as the dashboard, so the API, MCP and the screens agree. Every call checks the token's projects and scopes:
/// a project outside the token is reported exactly like one that does not exist.
/// </summary>
public sealed class AiQueries(AppDbContext db, PageStatsQuery stats, IOptions<AppOptions> app, TimeProvider clock)
{
    public const string LatencyMetric =
        "Total HTML fetch duration (request start to body read, redirects included) of successful scheduled checks. " +
        "Re-checks and manual checks are excluded. Percentiles use linear interpolation over all samples in the period.";
    public const string MetricSource = "Scheduled HTTP checks run by this Project Monitor installation";
    public static readonly string[] SortOrders = ["regression", "p95", "url"];
    public static readonly string[] IncidentStatuses = ["open", "acknowledged", "resolved", "all"];

    /// <summary>The project the last call resolved, for the audit row.</summary>
    public Guid? ResolvedProjectId { get; private set; }

    private string Link(string path) => app.Value.Link(path);
    private static AiProjectInfo Info(Project p) => new(p.Id, p.Slug, p.Name, p.BaseUrl, p.Environment, p.TimeZone, p.IsDemo);
    private static AiPeriod Period(Period p) => new(p.From, p.To);

    private static void Require(AiCaller caller, string scope)
    {
        if (!caller.Scopes.Contains(scope)) throw AiAccessException.MissingScope(scope);
    }

    private static int Days(int? days)
    {
        var d = days ?? 30;
        if (!Periods.QuickRanges.Contains(d)) throw AiAccessException.Invalid("days must be 7, 14, 30 or 60.");
        return d;
    }

    private static (int Offset, int Limit) Page(int? offset, int? limit)
    {
        var o = offset ?? 0;
        var l = limit ?? 25;
        if (o is < 0 or > 10_000) throw AiAccessException.Invalid("offset must be between 0 and 10000.");
        if (l is < 1 or > 100) throw AiAccessException.Invalid("limit must be between 1 and 100.");
        return (o, l);
    }

    /// <summary>Accepts a project ID or slug. Projects the token may not see are reported as not found.</summary>
    private async Task<Project> ProjectAsync(AiCaller caller, string? reference, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(reference)) throw AiAccessException.Invalid("project is required (project ID or slug).");
        reference = reference.Trim();
        var project = Guid.TryParse(reference, out var id)
            ? await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id, ct)
            : await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Slug == reference.ToLowerInvariant(), ct);
        if (project is null || !caller.Projects.Contains(project.Id))
            throw AiAccessException.NotFound($"No project '{(reference.Length > 80 ? reference[..80] : reference)}' is available to this token.");
        ResolvedProjectId = project.Id;
        return project;
    }

    private AiFreshness Freshness(DateTimeOffset? last, DateTimeOffset now) =>
        new(last, last is { } l ? (long)Math.Max(0, (now - l).TotalSeconds) : null);

    public async Task<AiProjectList> ListProjectsAsync(AiCaller caller, CancellationToken ct)
    {
        Require(caller, AiScopes.Monitoring);
        var now = clock.GetUtcNow();
        var ids = caller.Projects.ToList();
        var projects = await db.Projects.AsNoTracking().Where(p => ids.Contains(p.Id)).OrderBy(p => p.IsDemo).ThenBy(p => p.Name).ThenBy(p => p.Id).ToListAsync(ct);
        var pages = await db.Set<MonitoredPage>().AsNoTracking().Where(p => ids.Contains(p.ProjectId) && p.Status == PageStatus.Active)
            .GroupBy(p => p.ProjectId).Select(g => new { g.Key, Count = g.Count(), Last = g.Max(p => p.LastCheckedAt) }).ToDictionaryAsync(g => g.Key, ct);
        var open = await db.Incidents.AsNoTracking().Where(i => ids.Contains(i.ProjectId) && i.Status != IncidentStatus.Resolved)
            .GroupBy(i => i.ProjectId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, ct);

        var items = projects.Select(p =>
        {
            var pg = pages.GetValueOrDefault(p.Id);
            return new AiProjectListItem(p.Id, p.Slug, p.Name, p.BaseUrl, p.Environment, p.TimeZone, p.IsDemo,
                pg?.Count ?? 0, open.GetValueOrDefault(p.Id), Freshness(pg?.Last, now), Link($"/p/{p.Slug}"));
        }).ToList();
        return new AiProjectList(now, items.Count, items);
    }

    public async Task<AiProjectOverview> GetProjectOverviewAsync(AiCaller caller, string? project, int? days, CancellationToken ct)
    {
        Require(caller, AiScopes.Monitoring);
        var d = Days(days);
        var p = await ProjectAsync(caller, project, ct);
        var now = clock.GetUtcNow();
        var summary = await stats.ProjectAsync(p.Id, d, null, p.TimeZone, ct);

        var pages = await db.Set<MonitoredPage>().AsNoTracking().Where(x => x.ProjectId == p.Id && x.Status == PageStatus.Active)
            .Select(x => new { x.LastOutcome, x.LastCheckedAt, x.MissingFromDiscovery }).ToListAsync(ct);
        var counts = new AiPageCounts(pages.Count,
            pages.Count(x => x.LastOutcome is { } o && o != CheckOutcome.Success),
            pages.Count(x => x.LastCheckedAt is null),
            pages.Count(x => x.MissingFromDiscovery));

        var openIncidents = await db.Incidents.AsNoTracking().Include(i => i.Resources)
            .Where(i => i.ProjectId == p.Id && i.Status != IncidentStatus.Resolved)
            .OrderByDescending(i => i.OpenedAt).ThenByDescending(i => i.Number).ToListAsync(ct);
        var incidents = new AiIncidentCounts(openIncidents.Count, openIncidents.Count(i => i.Status == IncidentStatus.Acknowledged),
            openIncidents.Count == 0 ? null : Summary(p, openIncidents[0]));

        var missing = new List<string>();
        if (p.IsDemo) missing.Add("Demo project: synthetic data, not monitored.");
        if (summary.ScheduledChecks == 0) missing.Add("No scheduled checks completed in the current period.");
        if (!summary.HasBaseline)
            missing.Add("No comparable baseline: no page has successful scheduled checks in both periods yet, so previousP95Ms and p95ChangePct are null and p95Ms pools all pages with current data.");
        if (summary.Coverage is { } c && c < 0.9)
            missing.Add($"Coverage is {c:P0}: some expected scheduled checks did not run (worker stopped, paused or newly added pages).");

        return new AiProjectOverview(now, Info(p), d, Period(summary.Periods.Current), Period(summary.Periods.Previous),
            new AiLatencySummary(LatencyMetric, "ms", summary.CohortPages, summary.HasBaseline,
                summary.P95Ms, summary.PreviousP95Ms, summary.P95ChangePct, summary.MedianMs),
            summary.Availability, summary.ScheduledChecks, summary.Coverage, counts, incidents,
            Freshness(pages.Max(x => x.LastCheckedAt), now), MetricSource, missing, Link($"/p/{p.Slug}?days={d}"));
    }

    public async Task<AiLatencyComparison> ComparePageLatencyAsync(AiCaller caller, string? project, int? days, string? sort, int? offset, int? limit, CancellationToken ct)
    {
        Require(caller, AiScopes.Monitoring);
        var d = Days(days);
        var order = (sort ?? "regression").Trim().ToLowerInvariant();
        if (!SortOrders.Contains(order)) throw AiAccessException.Invalid("sort must be regression, p95 or url.");
        var (o, l) = Page(offset, limit);
        var p = await ProjectAsync(caller, project, ct);
        var periods = Periods.For(d, clock.GetUtcNow());
        var rows = await stats.PagesAsync(p.Id, d, includeInactive: false, ct);

        IEnumerable<PageLatencyRow> sorted = order switch
        {
            // Largest relative p95 increase first; pages without a comparison come last. Ties: URL, then ID.
            "regression" => rows.OrderBy(r => r.P95ChangePct is null).ThenByDescending(r => r.P95ChangePct ?? 0).ThenBy(r => r.Url, StringComparer.Ordinal).ThenBy(r => r.PageId),
            "p95" => rows.OrderBy(r => r.Current.P95Ms is null).ThenByDescending(r => r.Current.P95Ms ?? 0).ThenBy(r => r.Url, StringComparer.Ordinal).ThenBy(r => r.PageId),
            _ => rows.OrderBy(r => r.Url, StringComparer.Ordinal).ThenBy(r => r.PageId),
        };
        var page = sorted.Skip(o).Take(l).Select(r => new AiPageLatency(
            r.PageId, r.Url, r.Priority.ToString().ToLowerInvariant(), r.Status.ToString().ToLowerInvariant(), r.LastCheckedAt,
            r.LastOutcome?.ToString().ToLowerInvariant(), Figures(r.Current), Figures(r.Previous),
            Round(r.P95ChangeMs), Round(r.P95ChangePct, 4), r.Current.P95Ms is not null && r.Previous.P95Ms is not null,
            r.Current.Successful == 0 ? "No successful scheduled checks in the current period."
            : r.Previous.Successful == 0 ? "No successful scheduled checks in the previous period (new page, or it was failing), so there is no baseline."
            : null,
            Link($"/p/{p.Slug}/pages/{r.PageId}?days={d}"))).ToList();

        return new AiLatencyComparison(clock.GetUtcNow(), Info(p), d, Period(periods.Current), Period(periods.Previous),
            LatencyMetric, "ms", order, rows.Count, o, l, o + l < rows.Count ? o + l : null, page, Link($"/p/{p.Slug}/pages?days={d}"));
    }

    private static AiPeriodFigures Figures(PeriodStats s) =>
        new(Round(s.P95Ms), Round(s.MedianMs), Round(s.TtfbP95Ms), s.Scheduled, s.Successful, Round(s.Availability, 4), s.Expected, Round(s.Coverage, 4));

    /// <summary>Milliseconds to 0.1 ms and ratios to 4 decimals: precise enough, and stable across transports.</summary>
    private static double? Round(double? v, int digits = 1) => v is { } x ? Math.Round(x, digits, MidpointRounding.AwayFromZero) : null;

    public async Task<AiIncidentList> ListIncidentsAsync(AiCaller caller, string? project, string? status, int? offset, int? limit, CancellationToken ct)
    {
        Require(caller, AiScopes.Monitoring);
        var filter = (status ?? "open").Trim().ToLowerInvariant();
        if (!IncidentStatuses.Contains(filter)) throw AiAccessException.Invalid("status must be open, acknowledged, resolved or all.");
        var (o, l) = Page(offset, limit);
        var p = await ProjectAsync(caller, project, ct);

        var q = db.Incidents.AsNoTracking().Where(i => i.ProjectId == p.Id);
        q = filter switch
        {
            "open" => q.Where(i => i.Status != IncidentStatus.Resolved),
            "acknowledged" => q.Where(i => i.Status == IncidentStatus.Acknowledged),
            "resolved" => q.Where(i => i.Status == IncidentStatus.Resolved),
            _ => q,
        };
        var total = await q.CountAsync(ct);
        var items = await q.Include(i => i.Resources)
            .OrderBy(i => i.Status == IncidentStatus.Resolved).ThenByDescending(i => i.OpenedAt).ThenByDescending(i => i.Number)
            .Skip(o).Take(l).ToListAsync(ct);
        return new AiIncidentList(clock.GetUtcNow(), Info(p), filter, total, o, l, o + l < total ? o + l : null,
            items.Select(i => Summary(p, i)).ToList());
    }

    public async Task<AiIncidentDetail> GetIncidentAsync(AiCaller caller, string? project, string? incident, CancellationToken ct)
    {
        Require(caller, AiScopes.Monitoring);
        var p = await ProjectAsync(caller, project, ct);
        var text = incident?.Trim().ToUpperInvariant() ?? "";
        if (text.StartsWith("INC-")) text = text[4..];
        if (!int.TryParse(text, out var number) || number <= 0) throw AiAccessException.Invalid("incident must be a number or a code like INC-007.");
        var i = await db.Incidents.AsNoTracking().Include(x => x.Resources).Include(x => x.Events)
            .FirstOrDefaultAsync(x => x.ProjectId == p.Id && x.Number == number, ct)
            ?? throw AiAccessException.NotFound($"Project {p.Slug} has no incident INC-{number:000}.");
        return new AiIncidentDetail(clock.GetUtcNow(), Info(p), Summary(p, i), i.LastSuccessBeforeAt,
            i.Resources.OrderBy(r => r.FirstFailedAt).ThenBy(r => r.Label, StringComparer.Ordinal)
                .Select(r => new AiIncidentResource(r.Label, r.FirstFailedAt, r.LastFailedAt, r.RecoveredAt, r.LastObserved)).ToList(),
            i.Events.OrderBy(e => e.At).ThenBy(e => e.Id).Select(e => new AiIncidentEvent(e.At, e.Type, e.Actor, e.Channel, e.Detail)).ToList());
    }

    private AiIncidentSummary Summary(Project p, Incident i) => new(
        i.Number, i.Code, i.Title, i.Status.ToString().ToLowerInvariant(), i.Severity.ToString().ToLowerInvariant(), i.Module,
        i.OpenedAt, i.LastFailureAt, i.AcknowledgedAt, i.AcknowledgedBy, i.ResolvedAt, i.MutedUntil, i.FailureCount,
        i.Resources.Count, i.Observed, i.Expected, Link($"/p/{p.Slug}/incidents/{i.Number}"));

    public async Task<AiUnavailable> GetSearchMetricsAsync(AiCaller caller, string? project, CancellationToken ct)
    {
        Require(caller, AiScopes.Search);
        var p = await ProjectAsync(caller, project, ct);
        return new AiUnavailable(clock.GetUtcNow(), Info(p), false,
            "Search metrics are not collected yet: the Google Search Console, Google Analytics 4 and Chrome UX Report connectors are planned for a later release.",
            ["Google Search Console", "Google Analytics 4", "Chrome UX Report"], Link($"/p/{p.Slug}/integrations"));
    }

    public async Task<AiUnavailable> GetExposureSummaryAsync(AiCaller caller, string? project, CancellationToken ct)
    {
        Require(caller, AiScopes.Exposure);
        var p = await ProjectAsync(caller, project, ct);
        return new AiUnavailable(clock.GetUtcNow(), Info(p), false,
            "Exposure monitoring is not enabled in this release, so there are no exposure counts to report.",
            [], Link($"/p/{p.Slug}"));
    }
}

/// <summary>Runs an operation for a caller and writes one audit row with token, project, operation, transport and outcome.</summary>
public sealed class AiGateway(AppDbContext db, AuditLog audit, AiQueries queries)
{
    public async Task<T> RunAsync<T>(AiCaller caller, string operation, Func<AiQueries, CancellationToken, Task<T>> op, CancellationToken ct)
    {
        try
        {
            var result = await op(queries, ct);
            audit.Add(db, $"ai.{operation}", "ok", caller.Actor, caller.Ip, queries.ResolvedProjectId, caller.Transport);
            await db.SaveChangesAsync(ct);
            return result;
        }
        catch (AiAccessException ex)
        {
            audit.Add(db, $"ai.{operation}", ex.Code, caller.Actor, caller.Ip, queries.ResolvedProjectId, caller.Transport);
            await db.SaveChangesAsync(ct);
            throw;
        }
    }
}
