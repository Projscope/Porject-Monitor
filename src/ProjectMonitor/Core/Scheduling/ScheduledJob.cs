namespace ProjectMonitor.Core.Scheduling;

/// <summary>
/// A recurring unit of work: one row per (project, module, check type, resource).
/// The row is durable: due time, lease and manual requests survive restarts.
/// </summary>
public sealed class ScheduledJob
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid ProjectId { get; set; }
    public required string Module { get; set; }
    public required string CheckType { get; set; }
    /// <summary>The resource the job works on (for example a page). Null for project-wide jobs.</summary>
    public Guid? ResourceId { get; set; }

    public DateTimeOffset DueAt { get; set; }
    /// <summary>The next regular slot. Re-checks and manual runs never move it.</summary>
    public DateTimeOffset NextScheduledAt { get; set; }
    public JobTrigger PendingTrigger { get; set; } = JobTrigger.Scheduled;
    public string? RequestedBy { get; set; }
    public DateTimeOffset? RequestedAt { get; set; }
    /// <summary>Last accepted manual request; used for the per-resource manual rate limit.</summary>
    public DateTimeOffset? LastManualRequestAt { get; set; }

    /// <summary>Set while a worker owns the job. An expired lease means the run was lost and the job is due again.</summary>
    public Guid? LeaseId { get; set; }
    public DateTimeOffset? LeaseExpiresAt { get; set; }
    public int Attempts { get; set; }

    public DateTimeOffset? LastStartedAt { get; set; }
    public DateTimeOffset? LastFinishedAt { get; set; }
    public string? LastOutcome { get; set; }
    public bool Paused { get; set; }
}

public enum JobTrigger
{
    Scheduled = 0,
    Recheck = 1,
    Manual = 2,
}

public static class CheckTypes
{
    public const string PageProbe = "page-probe";
    public const string Discovery = "discovery";
}
