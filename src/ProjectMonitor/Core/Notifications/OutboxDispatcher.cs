using Microsoft.EntityFrameworkCore;
using ProjectMonitor.Core.Data;

namespace ProjectMonitor.Core.Notifications;

/// <summary>A delivery channel. Slice 1 ships the in-app inbox; Web Push, Telegram and Slack plug in later.</summary>
public interface INotificationChannel
{
    string Name { get; }
    Task SendAsync(OutboxMessage message, CancellationToken ct);
}

/// <summary>The dashboard inbox: delivery is the stored row itself, shown in the UI until read.</summary>
public sealed class InboxChannel : INotificationChannel
{
    public const string ChannelName = "inbox";
    public string Name => ChannelName;
    public Task SendAsync(OutboxMessage message, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>Where a project's notifications go. Slice 1: every project notifies the inbox.</summary>
public sealed class NotificationRouting
{
    public IReadOnlyList<(string Channel, string Destination)> DestinationsFor(Guid projectId, bool urgent)
        => [(InboxChannel.ChannelName, "dashboard")];
}

/// <summary>
/// Delivers due outbox rows with retries and backoff. A channel that fails only delays its own rows.
/// Delivery is at-least-once per row; rows are created exactly once thanks to their unique dedup key.
/// </summary>
public sealed class OutboxDispatcher(
    AppDbContext db,
    IEnumerable<INotificationChannel> channels,
    TimeProvider clock,
    ILogger<OutboxDispatcher> log)
{
    private const int MaxAttempts = 12;

    public async Task<int> DeliverDueAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var due = await db.Outbox
            .Where(o => o.SentAt == null && o.NextAttemptAt <= now && o.Attempts < MaxAttempts)
            .OrderBy(o => o.Id).Take(50).ToListAsync(ct);
        var byName = channels.ToDictionary(c => c.Name);
        var sent = 0;

        foreach (var msg in due)
        {
            if (!byName.TryGetValue(msg.Channel, out var channel))
            {
                msg.LastError = "channel not configured";
                msg.Attempts = MaxAttempts;
                continue;
            }
            try
            {
                await channel.SendAsync(msg, ct);
                msg.SentAt = clock.GetUtcNow();
                msg.LastError = null;
                sent++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                msg.Attempts++;
                msg.LastError = ex.GetType().Name;
                msg.NextAttemptAt = clock.GetUtcNow() + TimeSpan.FromSeconds(Math.Min(15 * Math.Pow(2, msg.Attempts), 3600));
                log.LogWarning("Delivery via {Channel} failed (attempt {Attempt}): {Error}", msg.Channel, msg.Attempts, ex.GetType().Name);
            }
        }
        await db.SaveChangesAsync(ct);
        return sent;
    }
}
