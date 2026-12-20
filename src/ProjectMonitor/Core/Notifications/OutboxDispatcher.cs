using Microsoft.EntityFrameworkCore;
using ProjectMonitor.Core.Data;
using ProjectMonitor.Core.Security;

namespace ProjectMonitor.Core.Notifications;

/// <summary>A delivery channel: inbox, Web Push, Telegram or Slack. Resolved per delivery round in its own scope.</summary>
public interface INotificationChannel
{
    string Name { get; }
    /// <summary>Sends one row. Throw <see cref="ChannelRateLimitedException"/> when asked to slow down and
    /// <see cref="DeliveryAbandonedException"/> when the destination can never accept it.</summary>
    Task SendAsync(OutboxMessage message, CancellationToken ct);
}

/// <summary>The channel asked us to wait (HTTP 429 / Retry-After). Not counted as a failed attempt.</summary>
public sealed class ChannelRateLimitedException(TimeSpan retryAfter) : Exception("Rate limited by the channel")
{
    public TimeSpan RetryAfter { get; } = retryAfter < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : retryAfter;
}

/// <summary>The destination is gone or misconfigured; retrying cannot help (for example an expired push subscription).</summary>
public sealed class DeliveryAbandonedException(string reason) : Exception(reason);

/// <summary>The dashboard inbox: delivery is the stored row itself, shown in the UI until read.</summary>
public sealed class InboxChannel : INotificationChannel
{
    public const string ChannelName = Channels.Inbox;
    public string Name => ChannelName;
    public Task SendAsync(OutboxMessage message, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>
/// Where a notification goes. The inbox receives openings, recoveries and lockouts. Configured routes receive
/// urgent alerts; acknowledgement and mute updates go only to chat channels, which edit the original message.
/// Web Push "members" routes fan out to every user who may see the project and has subscribed a device.
/// </summary>
public sealed class NotificationRouting
{
    public async Task<IReadOnlyList<(string Channel, string Destination)>> DestinationsAsync(
        AppDbContext db, Guid? projectId, string kind, CancellationToken ct)
    {
        var result = new List<(string, string)>();
        if (kind is "opened" or "resolved" or "lockout" or "test")
            result.Add((Channels.Inbox, "dashboard"));

        var configured = await db.Set<ChannelSettings>().AsNoTracking()
            .Where(c => c.Enabled).Select(c => c.Channel).ToListAsync(ct);
        var routes = await db.Set<NotificationRoute>().AsNoTracking()
            .Where(r => r.ProjectId == projectId && r.Urgent).ToListAsync(ct);

        foreach (var route in routes)
        {
            if (!configured.Contains(route.Channel)) continue;
            var chatOnly = kind is "acknowledged" or "muted";
            if (chatOnly && !Channels.IsChat(route.Channel)) continue;

            if (route.Channel == Channels.WebPush)
                foreach (var userId in await PushRecipientsAsync(db, projectId, ct))
                    result.Add((Channels.WebPush, userId));
            else
                result.Add((route.Channel, route.Destination));
        }
        return result.Distinct().ToList();
    }

    /// <summary>Users who may see the project (administrators for security alerts) and have at least one device.</summary>
    private static async Task<List<string>> PushRecipientsAsync(AppDbContext db, Guid? projectId, CancellationToken ct)
    {
        var subscribed = db.Set<PushSubscription>().Select(s => s.UserId);
        var users = db.Users.Where(u => subscribed.Contains(u.Id));
        users = projectId is { } pid
            ? users.Where(u => u.IsAdministrator || db.Set<ProjectMember>().Any(m => m.ProjectId == pid && m.UserId == u.Id))
            : users.Where(u => u.IsAdministrator);
        return await users.Select(u => u.Id).OrderBy(id => id).ToListAsync(ct);
    }
}

/// <summary>
/// Delivers due outbox rows with retries and backoff. Each channel is delivered in its own scope and task,
/// so a slow, failing or rate-limited channel only delays its own rows. When a channel fails, its other
/// due rows wait for the same retry time instead of hammering it. Rows are created once (unique dedup key)
/// and marked sent one by one, so a restart never re-sends delivered rows.
/// </summary>
public sealed class OutboxDispatcher(IServiceScopeFactory scopes, TimeProvider clock, ILogger<OutboxDispatcher> log)
{
    public const int MaxAttempts = 12;

    public async Task<int> DeliverDueAsync(CancellationToken ct)
    {
        List<string> channelsWithWork;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = clock.GetUtcNow();
            channelsWithWork = await db.Outbox
                .Where(o => o.SentAt == null && o.NextAttemptAt <= now && o.Attempts < MaxAttempts)
                .Select(o => o.Channel).Distinct().ToListAsync(ct);
        }
        var sent = await Task.WhenAll(channelsWithWork.Select(c => DeliverChannelAsync(c, ct)));
        return sent.Sum();
    }

    private async Task<int> DeliverChannelAsync(string channelName, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var channel = scope.ServiceProvider.GetServices<INotificationChannel>().FirstOrDefault(c => c.Name == channelName);
        var now = clock.GetUtcNow();
        var due = await db.Outbox
            .Where(o => o.Channel == channelName && o.SentAt == null && o.NextAttemptAt <= now && o.Attempts < MaxAttempts)
            .OrderBy(o => o.Id).Take(50).ToListAsync(ct);
        var sent = 0;

        foreach (var msg in due)
        {
            DateTimeOffset? holdUntil = null;
            if (channel is null)
            {
                msg.LastError = "channel not available";
                msg.Attempts = MaxAttempts;
            }
            else
            {
                try
                {
                    await channel.SendAsync(msg, ct);
                    msg.SentAt = clock.GetUtcNow();
                    msg.LastError = null;
                    sent++;
                }
                catch (ChannelRateLimitedException rl)
                {
                    holdUntil = clock.GetUtcNow() + rl.RetryAfter;
                    msg.NextAttemptAt = holdUntil.Value;
                    msg.LastError = "rate limited";
                    log.LogWarning("{Channel} asked to slow down; retrying in {Seconds:0} s", channelName, rl.RetryAfter.TotalSeconds);
                }
                catch (DeliveryAbandonedException gone)
                {
                    msg.Attempts = MaxAttempts;
                    msg.LastError = gone.Message;
                    log.LogInformation("Gave up a {Channel} notification: {Reason}", channelName, gone.Message);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    msg.Attempts++;
                    msg.LastError = ex.GetType().Name;
                    holdUntil = clock.GetUtcNow() + Backoff(msg.Attempts);
                    msg.NextAttemptAt = holdUntil.Value;
                    // Only the exception type is logged: messages from HTTP stacks can contain URLs with tokens.
                    log.LogWarning("Delivery via {Channel} failed (attempt {Attempt}): {Error}", channelName, msg.Attempts, ex.GetType().Name);
                }
            }
            await db.SaveChangesAsync(ct);

            if (holdUntil is { } until)
            {
                // The channel is down or throttling: hold its other due rows until the same time, without
                // counting an attempt against them.
                await db.Outbox.Where(o => o.Channel == channelName && o.SentAt == null && o.Id != msg.Id && o.NextAttemptAt < until)
                    .ExecuteUpdateAsync(s => s.SetProperty(o => o.NextAttemptAt, until), ct);
                break;
            }
        }
        return sent;
    }

    internal static TimeSpan Backoff(int attempts) => TimeSpan.FromSeconds(Math.Min(15 * Math.Pow(2, attempts - 1), 3600));
}
