namespace ProjectMonitor.Core.Projects;

/// <summary>Per-project enablement of a module registered in code.</summary>
public sealed class ProjectModule
{
    public Guid ProjectId { get; set; }
    public required string Module { get; set; }
    public bool Enabled { get; set; }
    public DateTimeOffset ChangedAt { get; set; }
}

public static class Modules
{
    public const string PageMonitoring = "page-monitoring";
}
