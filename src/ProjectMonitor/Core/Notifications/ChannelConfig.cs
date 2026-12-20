using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using ProjectMonitor.Core.Data;
using ProjectMonitor.Core.Notifications.WebPush;

namespace ProjectMonitor.Core.Notifications;

public sealed record TelegramSecrets(string BotToken);
public sealed record SlackSecrets(string BotToken, string AppToken);
public sealed record WebPushSecrets(string PrivateKey);

public sealed class AppOptions
{
    /// <summary>The dashboard's external base URL, used for links in push and chat messages.</summary>
    public string PublicUrl { get; set; } = "http://localhost:8080";

    public string Link(string? path) => path is null ? PublicUrl : PublicUrl.TrimEnd('/') + "/" + path.TrimStart('/');
}

public sealed class ChannelOptions
{
    public string TelegramApiBaseUrl { get; set; } = "https://api.telegram.org";
    public string SlackApiBaseUrl { get; set; } = "https://slack.com/api";
    public int TelegramPollTimeoutSeconds { get; set; } = 25;
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(10);
    /// <summary>VAPID "sub" claim: a mailto: address or https URL push services can contact. Apple requires one.</summary>
    public string? WebPushSubject { get; set; }
    /// <summary>Tests only: allows http push endpoints on private addresses (the fake push service).</summary>
    public bool AllowInsecurePushEndpoints { get; set; }
    /// <summary>Runs the Telegram long-poll and Slack Socket Mode listeners. Tests drive them directly instead.</summary>
    public bool ListenersEnabled { get; set; } = true;
}

/// <summary>
/// Reads and writes channel credentials. Secrets are encrypted with ASP.NET Core Data Protection (key ring on
/// the app volume) and never returned to the UI, logs, API or exports.
/// </summary>
public sealed class ChannelConfig(AppDbContext db, IDataProtectionProvider protection, TimeProvider clock)
{
    private IDataProtector Protector => protection.CreateProtector("ProjectMonitor.ChannelSecrets.v1");

    public Task<ChannelSettings?> GetAsync(string channel, CancellationToken ct)
        => db.Set<ChannelSettings>().AsNoTracking().FirstOrDefaultAsync(c => c.Channel == channel, ct);

    public async Task<List<ChannelSettings>> AllAsync(CancellationToken ct)
        => await db.Set<ChannelSettings>().AsNoTracking().ToListAsync(ct);

    /// <summary>The decrypted secrets of an enabled channel, or null.</summary>
    public async Task<T?> SecretsAsync<T>(string channel, CancellationToken ct) where T : class
    {
        var row = await GetAsync(channel, ct);
        if (row is not { Enabled: true, ProtectedSecrets: { } blob }) return null;
        return JsonSerializer.Deserialize<T>(Protector.Unprotect(blob));
    }

    public async Task SaveAsync<T>(string channel, T secrets, string? publicInfo, CancellationToken ct) where T : class
    {
        var row = await db.Set<ChannelSettings>().FirstOrDefaultAsync(c => c.Channel == channel, ct);
        if (row is null) db.Add(row = new ChannelSettings { Channel = channel });
        row.ProtectedSecrets = Protector.Protect(JsonSerializer.Serialize(secrets));
        row.PublicInfo = publicInfo;
        row.Enabled = true;
        row.Cursor = null;
        row.LastError = null;
        row.UpdatedAt = clock.GetUtcNow();
        await db.SaveChangesAsync(ct);
    }

    public async Task RemoveAsync(string channel, CancellationToken ct)
    {
        await db.Set<ChannelSettings>().Where(c => c.Channel == channel)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.Enabled, false).SetProperty(c => c.ProtectedSecrets, (string?)null)
                .SetProperty(c => c.PublicInfo, (string?)null).SetProperty(c => c.UpdatedAt, clock.GetUtcNow()), ct);
    }

    public async Task RecordStatusAsync(string channel, string? error, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (error is null)
            await db.Set<ChannelSettings>().Where(c => c.Channel == channel)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.LastConnectedAt, now).SetProperty(c => c.LastError, (string?)null), ct);
        else
            await db.Set<ChannelSettings>().Where(c => c.Channel == channel)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.LastError, error), ct);
    }

    /// <summary>Creates the VAPID key pair on first run. Web Push needs no account, so the channel is always enabled.</summary>
    public async Task<string> EnsureVapidAsync(CancellationToken ct)
    {
        var row = await GetAsync(Channels.WebPush, ct);
        if (row is { ProtectedSecrets: not null, PublicInfo: { } existing }) return existing;
        var (publicKey, privateKey) = WebPushCrypto.CreateVapidKeys();
        await SaveAsync(Channels.WebPush, new WebPushSecrets(privateKey), publicKey, ct);
        return publicKey;
    }
}
