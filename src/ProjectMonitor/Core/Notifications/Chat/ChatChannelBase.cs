using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ProjectMonitor.Core.Data;
using ProjectMonitor.Core.Incidents;

namespace ProjectMonitor.Core.Notifications.Chat;

/// <summary>What a chat message about an incident shows, rendered from the incident's current state.</summary>
public sealed record IncidentChatView(
    string Code,
    string Title,
    string ProjectName,
    string StateLine,
    string StateEmoji,
    string? Detail,
    string? ActivityLine,
    string Link,
    bool ShowAcknowledge,
    bool ShowMute,
    Guid IncidentId)
{
    public string PlainText()
    {
        var sb = new StringBuilder();
        sb.Append(StateEmoji).Append(' ').Append(Code).Append(" · ").AppendLine(StateLine);
        sb.AppendLine(Title);
        sb.Append(ProjectName);
        if (Detail is not null) sb.Append(" · ").Append(Detail);
        sb.AppendLine();
        if (ActivityLine is not null) sb.AppendLine(ActivityLine);
        sb.Append(Link);
        return sb.ToString();
    }

    public static IncidentChatView From(Incident incident, string projectName, string link, DateTimeOffset now)
    {
        var lastAck = incident.Events.Where(e => e.Type == "acknowledged").MaxBy(e => e.At);
        var muted = incident.MutedUntil is { } until && until > now && incident.Status != IncidentStatus.Resolved;
        var (state, emoji) = incident.Status switch
        {
            IncidentStatus.Resolved => ("Recovered", "✅"),
            IncidentStatus.Acknowledged => ("Acknowledged", "🟡"),
            _ when muted => ($"Open · muted until {Hm(incident.MutedUntil!.Value)} UTC", "🔕"),
            _ => ("Open", "🔴"),
        };
        string? activity = incident.Status switch
        {
            IncidentStatus.Resolved => $"Recovered at {Hm(incident.ResolvedAt ?? now)} UTC after {Duration(( incident.ResolvedAt ?? now) - incident.OpenedAt)}"
                                       + (lastAck is null ? "" : $" · acknowledged by {lastAck.Actor} via {lastAck.Channel}"),
            IncidentStatus.Acknowledged when lastAck is not null =>
                $"Acknowledged by {lastAck.Actor} via {lastAck.Channel} at {Hm(lastAck.At)} UTC. Checks keep running.",
            _ when muted => $"Muted by {incident.MutedBy}. Checks keep running; reminders resume automatically.",
            _ => $"Opened {Hm(incident.OpenedAt)} UTC · {incident.FailureCount} failed checks",
        };
        var detail = incident.Observed is null ? null : $"observed {incident.Observed}, expected {incident.Expected}";
        return new IncidentChatView(incident.Code, incident.Title, projectName, state, emoji, detail, activity, link,
            ShowAcknowledge: incident.Status == IncidentStatus.Open,
            ShowMute: incident.Status != IncidentStatus.Resolved && !muted,
            incident.Id);
    }

    private static string Hm(DateTimeOffset t) => t.UtcDateTime.ToString("HH:mm", CultureInfo.InvariantCulture);

    internal static string Duration(TimeSpan t) =>
        t.TotalMinutes < 1 ? $"{t.TotalSeconds:0} s" : t.TotalHours < 1 ? $"{t.TotalMinutes:0} min" : $"{t.TotalHours:0.#} h";
}

/// <summary>
/// Shared delivery rules for Telegram and Slack. The first notification about an incident posts a message
/// with Acknowledge and Mute buttons; every later state change edits that message in place. A reminder also
/// posts a short reply so people get notified, then refreshes the original.
/// </summary>
public abstract class ChatChannelBase(AppDbContext db, IOptions<AppOptions> app, TimeProvider clock) : INotificationChannel
{
    public abstract string Name { get; }

    protected abstract Task<string> PostAsync(string destination, IncidentChatView? view, string text, string? replyTo, CancellationToken ct);
    /// <summary>Returns false when the original message no longer exists.</summary>
    protected abstract Task<bool> EditAsync(string destination, string messageId, IncidentChatView view, CancellationToken ct);

    public async Task SendAsync(OutboxMessage message, CancellationToken ct)
    {
        if (message.IncidentId is not { } incidentId)
        {
            await PostAsync(message.Destination, null, $"{message.Title}\n{message.Body}\n{app.Value.Link(message.Link)}", null, ct);
            return;
        }

        var incident = await db.Incidents.AsNoTracking().Include(i => i.Events).FirstOrDefaultAsync(i => i.Id == incidentId, ct)
                       ?? throw new DeliveryAbandonedException("incident no longer exists");
        var projectName = await db.Projects.Where(p => p.Id == incident.ProjectId).Select(p => p.Name).FirstAsync(ct);
        var view = IncidentChatView.From(incident, projectName, app.Value.Link(message.Link), clock.GetUtcNow());

        var reference = await db.Set<ChatMessageRef>()
            .FirstOrDefaultAsync(r => r.IncidentId == incidentId && r.Channel == Name && r.Destination == message.Destination, ct);

        if (reference is not null && message.Kind == "reminder")
            await PostAsync(message.Destination, null, $"⏰ {incident.Code} is still failing. {message.Body}", reference.ExternalMessageId, ct);

        if (reference is not null && await EditAsync(message.Destination, reference.ExternalMessageId, view, ct))
            return;

        // First notification, or the original message was deleted: post a fresh one and remember it.
        var id = await PostAsync(message.Destination, view, view.PlainText(), null, ct);
        if (reference is null)
            db.Add(new ChatMessageRef { IncidentId = incidentId, Channel = Name, Destination = message.Destination, ExternalMessageId = id, SentAt = clock.GetUtcNow() });
        else
        {
            reference.ExternalMessageId = id;
            reference.SentAt = clock.GetUtcNow();
        }
    }
}
