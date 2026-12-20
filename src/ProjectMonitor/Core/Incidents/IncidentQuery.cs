using Microsoft.EntityFrameworkCore;
using ProjectMonitor.Core.Data;

namespace ProjectMonitor.Core.Incidents;

/// <summary>Read-only incident queries. Callers pass a project the user is authorized for.</summary>
public sealed class IncidentQuery(AppDbContext db)
{
    public Task<int> OpenCountAsync(Guid projectId, CancellationToken ct) =>
        db.Incidents.CountAsync(i => i.ProjectId == projectId && i.Status != IncidentStatus.Resolved, ct);

    public Task<Incident?> LatestOpenAsync(Guid projectId, CancellationToken ct) =>
        db.Incidents.AsNoTracking().Include(i => i.Resources)
            .Where(i => i.ProjectId == projectId && i.Status != IncidentStatus.Resolved)
            .OrderByDescending(i => i.OpenedAt).FirstOrDefaultAsync(ct);

    public Task<List<Incident>> ListAsync(Guid projectId, string? status, int take, CancellationToken ct)
    {
        var q = db.Incidents.AsNoTracking().Include(i => i.Resources).Where(i => i.ProjectId == projectId);
        q = status switch
        {
            "open" => q.Where(i => i.Status != IncidentStatus.Resolved),
            "acknowledged" => q.Where(i => i.Status == IncidentStatus.Acknowledged),
            "resolved" => q.Where(i => i.Status == IncidentStatus.Resolved),
            _ => q,
        };
        return q.OrderBy(i => i.Status == IncidentStatus.Resolved).ThenByDescending(i => i.OpenedAt)
            .Take(Math.Clamp(take, 1, 200)).ToListAsync(ct);
    }

    public Task<Incident?> GetAsync(Guid projectId, int number, CancellationToken ct) =>
        db.Incidents.AsNoTracking()
            .Include(i => i.Resources)
            .Include(i => i.Events.OrderBy(e => e.At).ThenBy(e => e.Id))
            .FirstOrDefaultAsync(i => i.ProjectId == projectId && i.Number == number, ct);
}
