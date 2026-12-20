namespace ProjectMonitor.Core.Projects;

/// <summary>A monitored project: one domain, its approved hosts and project-wide defaults.</summary>
public sealed class Project
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string Name { get; set; }
    /// <summary>URL-safe identifier used in dashboard links.</summary>
    public required string Slug { get; set; }
    /// <summary>Canonical base URL, e.g. https://meshdiff.com/.</summary>
    public required string BaseUrl { get; set; }
    public string Environment { get; set; } = "production";
    /// <summary>Hosts the probe may contact. The base URL's host is always included.</summary>
    public List<string> ApprovedHosts { get; set; } = [];
    /// <summary>IANA timezone used to display times for this project.</summary>
    public string TimeZone { get; set; } = "UTC";
    /// <summary>Allows probes to private, loopback and link-local addresses (home lab, office LAN, fixtures).</summary>
    public bool AllowPrivateAddresses { get; set; }
    /// <summary>Seeded demonstration data. Never probed; always labelled in the UI.</summary>
    public bool IsDemo { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public ProjectSchedule Schedule { get; set; } = new();
    public CrawlLimits Crawl { get; set; } = new();
    public IncidentPolicy Incidents { get; set; } = new();
}

/// <summary>Check interval defaults per page priority (spec: "Check interval defaults").</summary>
public sealed class ProjectSchedule
{
    public int CriticalIntervalSeconds { get; set; } = 60;
    public int NormalIntervalSeconds { get; set; } = 300;
    public int LowIntervalSeconds { get; set; } = 1800;
    public int TimeoutSeconds { get; set; } = 10;
    public int RecheckDelaySeconds { get; set; } = 30;
    public int RediscoveryIntervalHours { get; set; } = 24;
    /// <summary>Upper bound for all probe and crawl requests of this project.</summary>
    public int MaxRequestsPerMinute { get; set; } = 60;

    public const int MinIntervalSeconds = 60;
    public const int MaxIntervalSeconds = 86_400;
}

public sealed class CrawlLimits
{
    public int MaxDepth { get; set; } = 3;
    public int MaxPages { get; set; } = 200;
    public int MaxResponseBytes { get; set; } = 2 * 1024 * 1024;
}

public sealed class IncidentPolicy
{
    /// <summary>Consecutive failed checks (scheduled, re-check or manual) that open an incident.</summary>
    public int ConsecutiveFailures { get; set; } = 3;
    /// <summary>An open, unacknowledged, unmuted incident alerts again every this many minutes. 0 turns reminders off.</summary>
    public int RepeatAlertMinutes { get; set; } = 60;
}
