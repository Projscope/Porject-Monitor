using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using ProjectMonitor.Core.AiAccess;

namespace ProjectMonitor.Api;

/// <summary>One serializer for /api/v1 and /mcp, so both return byte-identical JSON for the same question.</summary>
public static class AiJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };
}

/// <summary>The authenticated token behind a request: its projects and scopes, and the transport used.</summary>
public sealed record AiCaller(Guid TokenKey, string TokenId, IReadOnlySet<Guid> Projects, IReadOnlySet<string> Scopes, string Transport, string? Ip)
{
    public static AiCaller? From(ClaimsPrincipal user, string transport, string? ip)
    {
        if (user.Identity?.AuthenticationType != AiTokenAuthenticationHandler.Scheme) return null;
        var key = user.FindFirstValue(AiClaims.TokenKey);
        var id = user.FindFirstValue(AiClaims.TokenId);
        if (key is null || id is null) return null;
        return new AiCaller(Guid.Parse(key), id,
            user.FindAll(AiClaims.Project).Select(c => Guid.Parse(c.Value)).ToHashSet(),
            user.FindAll(AiClaims.Scope).Select(c => c.Value).ToHashSet(), transport, ip);
    }

    public string Actor => $"token:{TokenId}";
}

/// <summary>An error both transports report: HTTP status + code for the API, a tool error for MCP.</summary>
public sealed class AiAccessException(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    public static AiAccessException NotFound(string message) => new(404, "not_found", message);
    public static AiAccessException MissingScope(string scope) => new(403, "missing_scope", $"This token lacks the {scope} scope.");
    public static AiAccessException Invalid(string message) => new(400, "invalid_argument", message);
}

public sealed record AiPeriod(DateTimeOffset From, DateTimeOffset To);

public sealed record AiProjectInfo(Guid ProjectId, string Slug, string Name, string BaseUrl, string Environment, string TimeZone, bool IsDemo);

public sealed record AiFreshness(DateTimeOffset? LastCheckAt, long? AgeSeconds);

// list_projects
public sealed record AiProjectListItem(
    Guid ProjectId, string Slug, string Name, string BaseUrl, string Environment, string TimeZone, bool IsDemo,
    int ActivePages, int OpenIncidents, AiFreshness Freshness, string DashboardUrl);

public sealed record AiProjectList(DateTimeOffset GeneratedAt, int Count, IReadOnlyList<AiProjectListItem> Projects);

// get_project_overview
public sealed record AiLatencySummary(
    string Metric, string Unit, int ComparablePages, bool HasBaseline,
    double? P95Ms, double? PreviousP95Ms, double? P95ChangePct, double? MedianMs);

public sealed record AiPageCounts(int Active, int Failing, int NeverChecked, int MissingFromDiscovery);

public sealed record AiIncidentCounts(int Open, int Acknowledged, AiIncidentSummary? LatestOpen);

public sealed record AiProjectOverview(
    DateTimeOffset GeneratedAt,
    AiProjectInfo Project,
    int Days,
    AiPeriod CurrentPeriod,
    AiPeriod PreviousPeriod,
    AiLatencySummary Latency,
    double? Availability,
    long ScheduledChecks,
    double? Coverage,
    AiPageCounts Pages,
    AiIncidentCounts Incidents,
    AiFreshness Freshness,
    string MetricSource,
    IReadOnlyList<string> MissingData,
    string DashboardUrl);

// compare_page_latency
public sealed record AiPeriodFigures(
    double? P95Ms, double? MedianMs, double? TtfbP95Ms, long ScheduledChecks, long SuccessfulChecks,
    double? Availability, long ExpectedChecks, double? Coverage);

public sealed record AiPageLatency(
    Guid PageId, string Url, string Priority, string Status, DateTimeOffset? LastCheckedAt, string? LastOutcome,
    AiPeriodFigures Current, AiPeriodFigures Previous,
    double? P95ChangeMs, double? P95ChangePct, bool Comparable, string? MissingData, string DashboardUrl);

public sealed record AiLatencyComparison(
    DateTimeOffset GeneratedAt,
    AiProjectInfo Project,
    int Days,
    AiPeriod CurrentPeriod,
    AiPeriod PreviousPeriod,
    string Metric,
    string Unit,
    string Sort,
    int Total,
    int Offset,
    int Limit,
    int? NextOffset,
    IReadOnlyList<AiPageLatency> Pages,
    string DashboardUrl);

// list_incidents / get_incident
public sealed record AiIncidentSummary(
    int Number, string Code, string Title, string Status, string Severity, string Module,
    DateTimeOffset OpenedAt, DateTimeOffset LastFailureAt, DateTimeOffset? AcknowledgedAt, string? AcknowledgedBy,
    DateTimeOffset? ResolvedAt, DateTimeOffset? MutedUntil, int FailureCount, int AffectedResources,
    string? Observed, string? Expected, string DashboardUrl);

public sealed record AiIncidentList(
    DateTimeOffset GeneratedAt, AiProjectInfo Project, string Status, int Total, int Offset, int Limit, int? NextOffset,
    IReadOnlyList<AiIncidentSummary> Incidents);

public sealed record AiIncidentResource(string Label, DateTimeOffset FirstFailedAt, DateTimeOffset LastFailedAt, DateTimeOffset? RecoveredAt, string? LastObserved);

public sealed record AiIncidentEvent(DateTimeOffset At, string Type, string? Actor, string Channel, string? Detail);

public sealed record AiIncidentDetail(
    DateTimeOffset GeneratedAt, AiProjectInfo Project, AiIncidentSummary Incident, DateTimeOffset? LastSuccessBeforeAt,
    IReadOnlyList<AiIncidentResource> Resources, IReadOnlyList<AiIncidentEvent> Timeline);

// get_search_metrics / get_exposure_summary
public sealed record AiUnavailable(
    DateTimeOffset GeneratedAt, AiProjectInfo Project, bool Available, string Reason, IReadOnlyList<string> Sources, string DashboardUrl);
