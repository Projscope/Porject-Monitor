using ProjectMonitor.Core.Data;

namespace ProjectMonitor.Core.Security;

/// <summary>Adds audit rows through the caller's DbContext. Never pass secrets or passwords in detail.</summary>
public sealed class AuditLog(TimeProvider clock)
{
    public void Add(AppDbContext db, string action, string outcome, string? actor = null, string? ip = null,
        Guid? projectId = null, string? detail = null)
    {
        db.Audit.Add(new AuditEntry
        {
            At = clock.GetUtcNow(),
            Action = action,
            Outcome = outcome,
            Actor = actor,
            IpAddress = ip,
            ProjectId = projectId,
            Detail = detail is { Length: > 500 } ? detail[..500] : detail,
        });
    }
}
