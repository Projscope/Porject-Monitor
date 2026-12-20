using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using ProjectMonitor.Core.Projects;
using ProjectMonitor.Core.Security;

namespace ProjectMonitor.Core.Notifications;

public static class Channels
{
    public const string Inbox = "inbox";
    public const string WebPush = "webpush";
    public const string Telegram = "telegram";
    public const string Slack = "slack";

    public static readonly string[] Routable = [WebPush, Telegram, Slack];
    public static bool IsChat(string channel) => channel is Telegram or Slack;
    public static string Label(string channel) => channel switch
    {
        WebPush => "Web Push", Telegram => "Telegram", Slack => "Slack", Inbox => "Inbox", _ => channel,
    };
}

/// <summary>
/// Installation-wide credentials and state for one channel. Secrets are kept only in
/// <see cref="ProtectedSecrets"/>, encrypted with ASP.NET Core Data Protection.
/// </summary>
public sealed class ChannelSettings
{
    public required string Channel { get; set; }
    public bool Enabled { get; set; }
    public string? ProtectedSecrets { get; set; }
    /// <summary>Non-secret details shown in the UI: bot username, Slack team, VAPID public key.</summary>
    public string? PublicInfo { get; set; }
    /// <summary>Telegram getUpdates offset (last processed update id).</summary>
    public long? Cursor { get; set; }
    public DateTimeOffset? LastConnectedAt { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>
/// Where a project's notifications go. <see cref="ProjectId"/> null means security alerts (sign-in
/// lockouts) for administrators. Web Push routes use destination "members": every user who can see the
/// project and has subscribed a device.
/// </summary>
public sealed class NotificationRoute
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid? ProjectId { get; set; }
    public required string Channel { get; set; }
    public required string Destination { get; set; }
    public string? Label { get; set; }
    public bool Urgent { get; set; } = true;
    public bool Digest { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public const string Members = "members";
}

/// <summary>One browser or device subscribed to Web Push.</summary>
public sealed class PushSubscription
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string UserId { get; set; }
    public required string Endpoint { get; set; }
    /// <summary>The browser's P-256 public key (base64url, 65 bytes uncompressed).</summary>
    public required string P256dh { get; set; }
    /// <summary>The browser's 16-byte auth secret (base64url).</summary>
    public required string Auth { get; set; }
    public string? DeviceLabel { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? LastSuccessAt { get; set; }
}

/// <summary>Allow-list entry: a Telegram or Slack user ID linked to a Project Monitor user by an administrator.</summary>
public sealed class ChatLink
{
    public required string Channel { get; set; }
    public required string ExternalUserId { get; set; }
    public required string UserId { get; set; }
    public string? DisplayName { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
}

/// <summary>The chat message that announced an incident, so later state changes edit it in place.</summary>
public sealed class ChatMessageRef
{
    public Guid IncidentId { get; set; }
    public required string Channel { get; set; }
    public required string Destination { get; set; }
    /// <summary>Telegram message_id or Slack ts.</summary>
    public required string ExternalMessageId { get; set; }
    public DateTimeOffset SentAt { get; set; }
}

internal sealed class ChannelSettingsConfig : IEntityTypeConfiguration<ChannelSettings>
{
    public void Configure(EntityTypeBuilder<ChannelSettings> e)
    {
        e.ToTable("channel_settings", "core");
        e.HasKey(c => c.Channel);
        e.Property(c => c.Channel).HasMaxLength(20);
    }
}

internal sealed class NotificationRouteConfig : IEntityTypeConfiguration<NotificationRoute>
{
    public void Configure(EntityTypeBuilder<NotificationRoute> e)
    {
        e.ToTable("notification_routes", "core");
        e.Property(r => r.Channel).HasMaxLength(20);
        e.Property(r => r.Destination).HasMaxLength(200);
        e.Property(r => r.Label).HasMaxLength(200);
        e.HasIndex(r => new { r.ProjectId, r.Channel, r.Destination }).IsUnique().AreNullsDistinct(false);
        e.HasOne<Project>().WithMany().HasForeignKey(r => r.ProjectId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class PushSubscriptionConfig : IEntityTypeConfiguration<PushSubscription>
{
    public void Configure(EntityTypeBuilder<PushSubscription> e)
    {
        e.ToTable("push_subscriptions", "core");
        e.Property(s => s.Endpoint).HasMaxLength(2000);
        e.HasIndex(s => s.Endpoint).IsUnique();
        e.HasIndex(s => s.UserId);
        e.HasOne<AppUser>().WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class ChatLinkConfig : IEntityTypeConfiguration<ChatLink>
{
    public void Configure(EntityTypeBuilder<ChatLink> e)
    {
        e.ToTable("chat_links", "core");
        e.HasKey(l => new { l.Channel, l.ExternalUserId });
        e.Property(l => l.Channel).HasMaxLength(20);
        e.Property(l => l.ExternalUserId).HasMaxLength(64);
        e.HasOne<AppUser>().WithMany().HasForeignKey(l => l.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class ChatMessageRefConfig : IEntityTypeConfiguration<ChatMessageRef>
{
    public void Configure(EntityTypeBuilder<ChatMessageRef> e)
    {
        e.ToTable("chat_messages", "core");
        e.HasKey(m => new { m.IncidentId, m.Channel, m.Destination });
        e.HasOne<Incidents.Incident>().WithMany().HasForeignKey(m => m.IncidentId).OnDelete(DeleteBehavior.Cascade);
    }
}
