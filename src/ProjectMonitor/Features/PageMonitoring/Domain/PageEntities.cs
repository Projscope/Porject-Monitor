using ProjectMonitor.Core.Scheduling;

namespace ProjectMonitor.Features.PageMonitoring.Domain;

public sealed class MonitoredPage
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid ProjectId { get; set; }
    /// <summary>Normalized absolute URL; unique per project.</summary>
    public required string Url { get; set; }
    public PagePriority Priority { get; set; } = PagePriority.Normal;
    /// <summary>Overrides the project's interval for this page's priority.</summary>
    public int? IntervalOverrideSeconds { get; set; }
    /// <summary>Optional expected-content check: the HTML must contain this text.</summary>
    public string? ExpectedText { get; set; }
    public PageStatus Status { get; set; } = PageStatus.Active;
    public PageOrigin Origin { get; set; }

    public DateTimeOffset FirstSeenAt { get; set; }
    public DateTimeOffset? LastSeenInDiscoveryAt { get; set; }
    /// <summary>True when the last discovery run did not find the page. History is kept.</summary>
    public bool MissingFromDiscovery { get; set; }

    public int ConsecutiveFailures { get; set; }
    /// <summary>Sample time of the first failure in the current streak; null while healthy. Added in migration 2.</summary>
    public DateTimeOffset? FailingSince { get; set; }
    public DateTimeOffset? LastCheckedAt { get; set; }
    public CheckOutcome? LastOutcome { get; set; }
    public int? LastStatusCode { get; set; }
    public DateTimeOffset? LastSuccessAt { get; set; }

    public List<PageReferrer> Referrers { get; set; } = [];
}

public enum PagePriority { Critical = 0, Normal = 1, Low = 2 }
public enum PageStatus { Active = 0, Excluded = 1, Archived = 2 }
public enum PageOrigin { Root = 0, Sitemap = 1, Link = 2, Manual = 3 }

/// <summary>Where discovery found the page: a referring page or a sitemap.</summary>
public sealed class PageReferrer
{
    public Guid PageId { get; set; }
    public required string ReferrerUrl { get; set; }
    public PageOrigin Kind { get; set; }
    public DateTimeOffset FirstSeenAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
}

/// <summary>One probe result. Immutable once written; <see cref="RunId"/> makes writes idempotent.</summary>
public sealed class PageObservation
{
    public long Id { get; set; }
    public Guid RunId { get; set; }
    public Guid PageId { get; set; }
    public Guid ProjectId { get; set; }
    /// <summary>Sample time: when the request started (UTC).</summary>
    public DateTimeOffset At { get; set; }
    public JobTrigger Trigger { get; set; }
    public CheckOutcome Outcome { get; set; }
    public int? StatusCode { get; set; }
    public string? RedirectTo { get; set; }
    public int? TtfbMs { get; set; }
    public int? TotalMs { get; set; }
    public required string ProbeId { get; set; }
    public string? Error { get; set; }
    public bool? ContentMatched { get; set; }
}

public enum CheckOutcome
{
    Success = 0,
    HttpError = 1,
    Timeout = 2,
    NetworkError = 3,
    ContentMismatch = 4,
    Blocked = 5,
}

/// <summary>
/// The interval in force for a page from <see cref="EffectiveFrom"/> on. 0 means "not scheduled"
/// (excluded, archived or module disabled). Coverage uses these segments to count expected checks.
/// </summary>
public sealed class PageScheduleSegment
{
    public long Id { get; set; }
    public Guid PageId { get; set; }
    public DateTimeOffset EffectiveFrom { get; set; }
    public int IntervalSeconds { get; set; }
}

public sealed class DiscoveryRun
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid ProjectId { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public JobTrigger Trigger { get; set; }
    public int PagesFound { get; set; }
    public int NewPages { get; set; }
    public int MissingPages { get; set; }
    public int Requests { get; set; }
    public int BrokenLinks { get; set; }
    public string? Notes { get; set; }
}

public static class CheckOutcomeExtensions
{
    public static bool IsFailure(this CheckOutcome o) => o != CheckOutcome.Success;
}
