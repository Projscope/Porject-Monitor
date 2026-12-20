using Microsoft.AspNetCore.Identity;

namespace ProjectMonitor.Core.Security;

public sealed class AppUser : IdentityUser
{
    /// <summary>Lockout number n for the escalating rule: lockout lasts n × base, capped.</summary>
    public int LockoutCount { get; set; }
    public DateTimeOffset? LastFailedSignInAt { get; set; }
    public string TimeZone { get; set; } = "UTC";
    public bool IsAdministrator { get; set; }
}

public sealed class AuditEntry
{
    public long Id { get; set; }
    public DateTimeOffset At { get; set; }
    public required string Action { get; set; }
    public required string Outcome { get; set; }
    public string? Actor { get; set; }
    public string? IpAddress { get; set; }
    public Guid? ProjectId { get; set; }
    public string? Detail { get; set; }
}
