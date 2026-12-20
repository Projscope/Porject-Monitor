namespace ProjectMonitor.Core.Notifications;

/// <summary>
/// One notification for one destination. Written in the same transaction as the incident change
/// that caused it; the unique <see cref="DedupKey"/> prevents duplicates across retries and restarts.
/// </summary>
public sealed class OutboxMessage
{
    public long Id { get; set; }
    public required string DedupKey { get; set; }
    public required string Channel { get; set; }
    public required string Destination { get; set; }
    public Guid ProjectId { get; set; }
    public Guid? IncidentId { get; set; }
    public bool Urgent { get; set; }
    /// <summary>What happened: opened, reminder, acknowledged, muted, resolved, lockout or test.</summary>
    public string Kind { get; set; } = "info";
    public required string Title { get; set; }
    public required string Body { get; set; }
    public string? Link { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset NextAttemptAt { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset? SentAt { get; set; }
    public string? LastError { get; set; }
    /// <summary>Read flag for the in-app inbox channel.</summary>
    public DateTimeOffset? ReadAt { get; set; }
}
