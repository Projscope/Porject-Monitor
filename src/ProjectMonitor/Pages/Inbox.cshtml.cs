using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using ProjectMonitor.Core.Data;
using ProjectMonitor.Core.Notifications;
using ProjectMonitor.Core.Security;
using ProjectMonitor.Web;

namespace ProjectMonitor.Pages;

/// <summary>The in-app notification inbox: delivered outbox rows for projects the user can access.</summary>
public sealed class InboxModel(AppDbContext db, ProjectAccess access, ProjectContext ctx) : PageModel
{
    public List<OutboxMessage> Messages { get; private set; } = [];
    public Dictionary<Guid, string> ProjectNames { get; private set; } = [];

    public async Task OnGetAsync(CancellationToken ct)
    {
        await ctx.LoadListAsync(HttpContext, ct);
        var projects = ctx.Projects;
        ProjectNames = projects.ToDictionary(p => p.Id, p => p.Name);
        var ids = projects.Select(p => p.Id).ToList();
        var admin = await access.IsAdministratorAsync(User);
        Messages = await db.Outbox.AsNoTracking()
            .Where(o => o.Channel == InboxChannel.ChannelName && o.SentAt != null
                        && (ids.Contains(o.ProjectId) || (admin && o.ProjectId == Guid.Empty)))
            .OrderByDescending(o => o.Id).Take(100).ToListAsync(ct);
    }
}
