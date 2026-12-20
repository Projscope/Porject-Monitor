namespace ProjectMonitor.Core.Incidents;

/// <summary>An incident groups failing observations that share a cause. Observations stay separate.</summary>
public sealed class Incident
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    /// <summary>Human-friendly number, shown as INC-014.</summary>
    public int Number { get; set; }
    public Guid ProjectId { get; set; }
    public required string Module { get; set; }
    /// <summary>Deduplication key for the shared cause, e.g. "http:{pageId}" or "unreachable:{host}".</summary>
    public required string CauseKey { get; set; }
    public required string Title { get; set; }
    public IncidentSeverity Severity { get; set; } = IncidentSeverity.Urgent;
    public IncidentStatus Status { get; set; } = IncidentStatus.Open;

    public string? Observed { get; set; }
    public string? Expected { get; set; }
    public int FailureCount { get; set; }
    public DateTimeOffset OpenedAt { get; set; }
    public DateTimeOffset LastFailureAt { get; set; }
    public DateTimeOffset? LastSuccessBeforeAt { get; set; }
    public DateTimeOffset? AcknowledgedAt { get; set; }
    public string? AcknowledgedBy { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }

    /// <summary>Repeat alerts are suppressed until this time ("Mute 1h"). Checks keep running.</summary>
    public DateTimeOffset? MutedUntil { get; set; }
    public string? MutedBy { get; set; }
    /// <summary>When the last urgent alert (opening or reminder) was queued; reminders repeat from here.</summary>
    public DateTimeOffset? LastAlertAt { get; set; }
    public int ReminderCount { get; set; }

    public List<IncidentResource> Resources { get; set; } = [];
    public List<IncidentEvent> Events { get; set; } = [];

    public string Code => $"INC-{Number:000}";
    public bool IsOpen => Status != IncidentStatus.Resolved;
}

public enum IncidentStatus { Open = 0, Acknowledged = 1, Resolved = 2 }
public enum IncidentSeverity { Urgent = 0, Maintenance = 1 }

/// <summary>Every resource ever affected by the incident is preserved.</summary>
public sealed class IncidentResource
{
    public Guid IncidentId { get; set; }
    public Guid ResourceId { get; set; }
    public required string Label { get; set; }
    public DateTimeOffset FirstFailedAt { get; set; }
    public DateTimeOffset LastFailedAt { get; set; }
    public DateTimeOffset? RecoveredAt { get; set; }
    public string? LastObserved { get; set; }
}

public sealed class IncidentEvent
{
    public long Id { get; set; }
    public Guid IncidentId { get; set; }
    public DateTimeOffset At { get; set; }
    public required string Type { get; set; }
    public string? Actor { get; set; }
    /// <summary>web, telegram, slack or system.</summary>
    public string Channel { get; set; } = "system";
    public string? Detail { get; set; }
}
