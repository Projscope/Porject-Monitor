using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ProjectMonitor.Core.Data;
using ProjectMonitor.Core.Incidents;
using ProjectMonitor.Core.Security;

namespace ProjectMonitor.Core.Notifications.Chat;

public enum ChatAction { Acknowledge, Mute, Status, Help }

public sealed record ChatCommand(
    string Channel,
    string ExternalUserId,
    string? DisplayName,
    ChatAction Action,
    Guid? IncidentId = null,
    bool IsPrivateChat = true);

/// <summary>
/// What to tell the sender. <see cref="Respond"/> is false for senders who are not allow-listed: they are ignored.
/// <see cref="Changed"/> is true when the action changed the incident.
/// </summary>
public sealed record ChatReply(bool Respond, string Text, bool Changed = false);

/// <summary>
/// The only things chat can do: acknowledge, mute for an hour, and ask for status. Senders must be linked to a
/// Project Monitor user by an administrator; actions go through the same incident service and project
/// authorization as the dashboard, and every attempt is audited with the channel.
/// </summary>
public sealed class ChatActions(
    AppDbContext db,
    UserManager<AppUser> users,
    ProjectAccess access,
    IncidentService incidents,
    AuditLog audit,
    IOptions<AppOptions> app,
    TimeProvider clock)
{
    public static readonly TimeSpan MuteDuration = TimeSpan.FromHours(1);

    public async Task<ChatReply> HandleAsync(ChatCommand cmd, CancellationToken ct)
    {
        var action = cmd.Action.ToString().ToLowerInvariant();
        var link = await db.Set<ChatLink>().AsNoTracking()
            .FirstOrDefaultAsync(l => l.Channel == cmd.Channel && l.ExternalUserId == cmd.ExternalUserId, ct);
        var user = link is null ? null : await users.FindByIdAsync(link.UserId);
        if (user is null)
        {
            audit.Add(db, $"chat.{action}", "unlinked", null,
                detail: $"{cmd.Channel} user {cmd.ExternalUserId} {Clip(cmd.DisplayName)}".Trim());
            await db.SaveChangesAsync(ct);
            return new ChatReply(false, "This account is not linked to Project Monitor.");
        }
        var actor = user.UserName!;

        switch (cmd.Action)
        {
            case ChatAction.Acknowledge or ChatAction.Mute:
            {
                var incident = cmd.IncidentId is { } id ? await db.Incidents.AsNoTracking().FirstOrDefaultAsync(i => i.Id == id, ct) : null;
                if (incident is null)
                    return await Audited(action, "not-found", actor, null, cmd, "That incident no longer exists.", ct);
                if (!await access.CanAccessAsync(user, incident.ProjectId, ct))
                    return await Audited(action, "forbidden", actor, incident.ProjectId, cmd, "You don't have access to that project.", ct);

                if (cmd.Action == ChatAction.Acknowledge)
                {
                    var ok = await incidents.AcknowledgeAsync(db, incident.Id, actor, cmd.Channel, ct);
                    return await Audited("acknowledge", ok ? "ok" : "not-open", actor, incident.ProjectId, cmd,
                        ok ? $"{incident.Code} acknowledged. Checks keep running."
                           : $"{incident.Code} is already {(incident.Status == IncidentStatus.Resolved ? "resolved" : "acknowledged")}.", ct, incident.Code);
                }
                else
                {
                    var ok = await incidents.MuteAsync(db, incident.Id, actor, cmd.Channel, MuteDuration, ct);
                    return await Audited("mute", ok ? "ok" : "resolved", actor, incident.ProjectId, cmd,
                        ok ? $"{incident.Code} muted for 1 hour. Checks keep running." : $"{incident.Code} is already resolved.", ct, incident.Code);
                }
            }
            case ChatAction.Status when !cmd.IsPrivateChat:
                return new ChatReply(true, "For privacy, send /status to me in a private chat.");
            case ChatAction.Status:
                audit.Add(db, "chat.status", "ok", actor, detail: cmd.Channel);
                await db.SaveChangesAsync(ct);
                return new ChatReply(true, await StatusTextAsync(user, ct));
            default:
                return new ChatReply(true, "Project Monitor bot. Use the Acknowledge and Mute buttons on alerts, or /status for open incidents and stale checks.");
        }
    }

    private async Task<ChatReply> Audited(string action, string outcome, string actor, Guid? projectId, ChatCommand cmd, string text,
        CancellationToken ct, string? code = null)
    {
        audit.Add(db, action is "acknowledge" or "mute" ? $"incident.{action}" : $"chat.{action}", outcome, actor, projectId: projectId,
            detail: $"{code ?? cmd.IncidentId?.ToString()} via {cmd.Channel}");
        await db.SaveChangesAsync(ct);
        return new ChatReply(true, text, Changed: outcome == "ok");
    }

    /// <summary>Open incidents and stale or never-run checks, for each project the user may see.</summary>
    public async Task<string> StatusTextAsync(AppUser user, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var staleBefore = now - TimeSpan.FromMinutes(5);
        var projects = await access.ProjectsForUserAsync(user, ct);
        var sb = new StringBuilder($"Project Monitor status · {now.UtcDateTime.ToString("HH:mm", CultureInfo.InvariantCulture)} UTC\n");
        if (projects.Count == 0) sb.AppendLine("You don't have access to any projects yet.");

        foreach (var p in projects)
        {
            sb.AppendLine();
            if (p.IsDemo) { sb.Append(p.Name).AppendLine(": demo data, not monitored"); continue; }
            var open = await db.Incidents.AsNoTracking().Where(i => i.ProjectId == p.Id && i.Status != IncidentStatus.Resolved)
                .OrderBy(i => i.Number).ToListAsync(ct);
            var jobs = await db.Jobs.AsNoTracking().Where(j => j.ProjectId == p.Id && !j.Paused)
                .Select(j => new { j.DueAt, j.LastFinishedAt, Running = j.LeaseId != null && j.LeaseExpiresAt > now }).ToListAsync(ct);
            var neverRun = jobs.Count(j => j.LastFinishedAt == null && j.DueAt < staleBefore && !j.Running);
            var stale = jobs.Count(j => j.LastFinishedAt != null && j.DueAt < staleBefore && !j.Running);

            sb.Append(p.Name).Append(": ").AppendLine(open.Count switch { 0 => "no open incidents", 1 => "1 open incident", var n => $"{n} open incidents" });
            foreach (var i in open.Take(10))
                sb.Append("  • ").Append(i.Code).Append(' ').Append(i.Title)
                  .AppendLine(i.Status == IncidentStatus.Acknowledged ? " (acknowledged)" : i.MutedUntil > now ? " (muted)" : "");
            sb.Append("  Checks: ").Append(jobs.Count).Append(" active");
            if (stale > 0) sb.Append(", ").Append(stale).Append(" overdue");
            if (neverRun > 0) sb.Append(", ").Append(neverRun).Append(" never run");
            sb.AppendLine();
        }
        sb.AppendLine().Append("Dashboard: ").Append(app.Value.PublicUrl);
        return sb.ToString();
    }

    private static string Clip(string? s) => s is null ? "" : s.Length > 60 ? s[..60] : s;
}
