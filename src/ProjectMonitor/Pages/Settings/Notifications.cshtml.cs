using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using ProjectMonitor.Core.Data;
using ProjectMonitor.Core.Notifications;
using ProjectMonitor.Core.Notifications.Chat;
using ProjectMonitor.Core.Security;
using ProjectMonitor.Web;

namespace ProjectMonitor.Pages.Settings;

/// <summary>
/// Settings → Channels (administrators): Telegram and Slack credentials, the Web Push key, the chat allow-list
/// and where security alerts go. Secrets are write-only: the page shows whether one is set, never its value.
/// </summary>
public sealed class NotificationsModel(
    ProjectAccess access, ProjectContext ctx, ChannelConfig config, TelegramConnector telegram, SlackConnector slack,
    AppDbContext db, AuditLog audit, UserManager<AppUser> users, TimeProvider clock) : PageModel
{
    public bool IsAdmin { get; private set; }
    public Dictionary<string, ChannelSettings> Settings { get; private set; } = [];
    public List<(ChatLink Link, string UserName)> Links { get; private set; } = [];
    public List<(string Channel, string ExternalId, string? Name, DateTimeOffset At)> Unlinked { get; private set; } = [];
    public List<NotificationRoute> SecurityRoutes { get; private set; } = [];
    public List<AppUser> Users { get; private set; } = [];
    [TempData] public string? Flash { get; set; }
    [TempData] public string? Error { get; set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        await ctx.LoadListAsync(HttpContext, ct);
        IsAdmin = await access.IsAdministratorAsync(User);
        if (!IsAdmin) return Page();
        Settings = (await config.AllAsync(ct)).ToDictionary(s => s.Channel);
        var links = await db.Set<ChatLink>().AsNoTracking().OrderBy(l => l.Channel).ThenBy(l => l.DisplayName).ToListAsync(ct);
        Users = await users.Users.AsNoTracking().OrderBy(u => u.UserName).ToListAsync(ct);
        var names = Users.ToDictionary(u => u.Id, u => u.UserName ?? u.Id);
        Links = links.Select(l => (l, names.GetValueOrDefault(l.UserId, "?"))).ToList();
        SecurityRoutes = await db.Set<NotificationRoute>().AsNoTracking().Where(r => r.ProjectId == null).OrderBy(r => r.Channel).ToListAsync(ct);

        // Recent messages from senders who are not on the allow-list, so an administrator can link them.
        var since = clock.GetUtcNow().AddDays(-7);
        var attempts = await db.Audit.AsNoTracking()
            .Where(a => a.Action.StartsWith("chat.") && a.Outcome == "unlinked" && a.At > since)
            .OrderByDescending(a => a.Id).Take(50).ToListAsync(ct);
        Unlinked = attempts.Select(a => ParseUnlinked(a.Detail, a.At)).Where(x => x is not null).Select(x => x!.Value)
            .Where(x => !links.Any(l => l.Channel == x.Channel && l.ExternalUserId == x.ExternalId))
            .DistinctBy(x => (x.Channel, x.ExternalId)).Take(10).ToList();
        return Page();
    }

    private static (string Channel, string ExternalId, string? Name, DateTimeOffset At)? ParseUnlinked(string? detail, DateTimeOffset at)
    {
        // "{channel} user {id} {name}"
        var parts = detail?.Split(' ', 4);
        if (parts is not { Length: >= 3 } || parts[1] != "user") return null;
        return (parts[0], parts[2], parts.Length > 3 ? parts[3] : null, at);
    }

    private async Task<bool> AdminAsync() => await access.IsAdministratorAsync(User);
    private string Actor => User.Identity!.Name!;

    public async Task<IActionResult> OnPostTelegramAsync(string? botToken, CancellationToken ct)
    {
        if (!await AdminAsync()) return Forbid();
        botToken = botToken?.Trim();
        if (string.IsNullOrEmpty(botToken) || !botToken.Contains(':'))
            return Fail("Paste the bot token BotFather gave you (it looks like 123456:ABC…).");
        try
        {
            var me = await telegram.Create(botToken).CallAsync("getMe", new { }, ct);
            var username = me.GetProperty("username").GetString();
            await config.SaveAsync(Channels.Telegram, new TelegramSecrets(botToken), "@" + username, ct);
            audit.Add(db, "channel.configure", "ok", Actor, detail: "telegram");
            await db.SaveChangesAsync(ct);
            return Done($"Telegram connected as @{username}. Message the bot, then link your account below.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            audit.Add(db, "channel.configure", "failed", Actor, detail: $"telegram: {ex.GetType().Name}");
            await db.SaveChangesAsync(ct);
            return Fail("Telegram rejected that token or could not be reached. Nothing was saved.");
        }
    }

    public async Task<IActionResult> OnPostSlackAsync(string? botToken, string? appToken, CancellationToken ct)
    {
        if (!await AdminAsync()) return Forbid();
        botToken = botToken?.Trim();
        appToken = appToken?.Trim();
        if (botToken?.StartsWith("xoxb-") != true || appToken?.StartsWith("xapp-") != true)
            return Fail("Slack needs a bot token (xoxb-…) and an app-level token with connections:write (xapp-…).");
        try
        {
            var api = slack.Create(new SlackSecrets(botToken, appToken));
            var auth = await api.BotAsync("auth.test", new { }, ct);
            await api.AppAsync("apps.connections.open", ct);   // proves Socket Mode is enabled for the app token
            var team = auth.TryGetProperty("team", out var t) ? t.GetString() : "Slack";
            await config.SaveAsync(Channels.Slack, new SlackSecrets(botToken, appToken), team, ct);
            audit.Add(db, "channel.configure", "ok", Actor, detail: "slack");
            await db.SaveChangesAsync(ct);
            return Done($"Slack connected to {team}. Invite the app to the channels you route alerts to.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            audit.Add(db, "channel.configure", "failed", Actor, detail: $"slack: {ex.GetType().Name}");
            await db.SaveChangesAsync(ct);
            return Fail("Slack rejected those tokens, or Socket Mode is not enabled for the app. Nothing was saved.");
        }
    }

    public async Task<IActionResult> OnPostRemoveAsync(string channel, CancellationToken ct)
    {
        if (!await AdminAsync()) return Forbid();
        if (!Channels.IsChat(channel)) return BadRequest();
        await config.RemoveAsync(channel, ct);
        audit.Add(db, "channel.remove", "ok", Actor, detail: channel);
        await db.SaveChangesAsync(ct);
        return Done($"{Channels.Label(channel)} disconnected. Its token was deleted.");
    }

    public async Task<IActionResult> OnPostLinkAsync(string channel, string externalId, string userId, string? displayName, CancellationToken ct)
    {
        if (!await AdminAsync()) return Forbid();
        externalId = externalId?.Trim() ?? "";
        var valid = channel switch
        {
            Channels.Telegram => long.TryParse(externalId, out var n) && n > 0,
            Channels.Slack => externalId.Length is > 2 and < 30 && externalId.All(char.IsLetterOrDigit) && char.IsUpper(externalId[0]),
            _ => false,
        };
        if (!valid) return Fail(channel == Channels.Slack ? "A Slack member ID looks like U012AB3CD." : "A Telegram user ID is a number.");
        var user = await users.FindByIdAsync(userId);
        if (user is null) return Fail("Choose a user.");
        var existing = await db.Set<ChatLink>().FirstOrDefaultAsync(l => l.Channel == channel && l.ExternalUserId == externalId, ct);
        if (existing is not null) db.Remove(existing);
        db.Add(new ChatLink
        {
            Channel = channel, ExternalUserId = externalId, UserId = user.Id, DisplayName = displayName?.Trim() is { Length: > 0 } d ? d[..Math.Min(d.Length, 80)] : null,
            CreatedAt = clock.GetUtcNow(), CreatedBy = Actor,
        });
        audit.Add(db, "chat.link", "ok", Actor, detail: $"{channel} {externalId} → {user.UserName}");
        await db.SaveChangesAsync(ct);
        return Done($"Linked {Channels.Label(channel)} {externalId} to {user.UserName}.");
    }

    public async Task<IActionResult> OnPostUnlinkAsync(string channel, string externalId, CancellationToken ct)
    {
        if (!await AdminAsync()) return Forbid();
        var n = await db.Set<ChatLink>().Where(l => l.Channel == channel && l.ExternalUserId == externalId).ExecuteDeleteAsync(ct);
        audit.Add(db, "chat.unlink", n > 0 ? "ok" : "missing", Actor, detail: $"{channel} {externalId}");
        await db.SaveChangesAsync(ct);
        return Done("Link removed. That account can no longer act from chat.");
    }

    public async Task<IActionResult> OnPostAddSecurityRouteAsync(string channel, string? destination, CancellationToken ct)
    {
        if (!await AdminAsync()) return Forbid();
        var (ok, dest, error) = RouteInput.Validate(channel, destination);
        if (!ok) return Fail(error!);
        if (await db.Set<NotificationRoute>().AnyAsync(r => r.ProjectId == null && r.Channel == channel && r.Destination == dest, ct))
            return Fail("That destination already receives security alerts.");
        db.Add(new NotificationRoute { ProjectId = null, Channel = channel, Destination = dest, Urgent = true, CreatedAt = clock.GetUtcNow() });
        audit.Add(db, "route.add", "ok", Actor, detail: $"security → {channel} {dest}");
        await db.SaveChangesAsync(ct);
        return Done("Security alerts will also go there.");
    }

    public async Task<IActionResult> OnPostRemoveRouteAsync(Guid id, CancellationToken ct)
    {
        if (!await AdminAsync()) return Forbid();
        await db.Set<NotificationRoute>().Where(r => r.Id == id && r.ProjectId == null).ExecuteDeleteAsync(ct);
        audit.Add(db, "route.remove", "ok", Actor, detail: "security");
        await db.SaveChangesAsync(ct);
        return Done("Removed.");
    }

    private RedirectResult Done(string message) { Flash = message; return Redirect("/settings/notifications"); }
    private RedirectResult Fail(string message) { Error = message; return Redirect("/settings/notifications"); }
}

/// <summary>Validation shared by project routes and security-alert routes.</summary>
public static class RouteInput
{
    public static (bool Ok, string Destination, string? Error) Validate(string channel, string? destination)
    {
        destination = destination?.Trim() ?? "";
        return channel switch
        {
            Channels.WebPush => (true, NotificationRoute.Members, null),
            Channels.Telegram when long.TryParse(destination, out _) => (true, destination, null),
            Channels.Telegram => (false, "", "A Telegram chat ID is a number (negative for groups), e.g. -1001234567890."),
            Channels.Slack when destination.Length is > 2 and < 30 && destination.All(char.IsLetterOrDigit) => (true, destination.ToUpperInvariant(), null),
            Channels.Slack => (false, "", "Use the Slack channel ID (e.g. C012AB3CD), shown in the channel's details."),
            _ => (false, "", "Unknown channel."),
        };
    }
}
