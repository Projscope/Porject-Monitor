using System.Buffers.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ProjectMonitor.Core.Data;
using ProjectMonitor.Core.Notifications;
using ProjectMonitor.Core.Security;
using ProjectMonitor.Web;

namespace ProjectMonitor.Pages;

/// <summary>The in-app notification inbox, plus this user's Web Push devices.</summary>
public sealed class InboxModel(AppDbContext db, ProjectAccess access, ProjectContext ctx, ChannelConfig config,
    UserManager<AppUser> users, AuditLog audit, IOptions<ChannelOptions> channelOptions, TimeProvider clock) : PageModel
{
    public const int MaxDevices = 20;
    public List<OutboxMessage> Messages { get; private set; } = [];
    public Dictionary<Guid, string> ProjectNames { get; private set; } = [];
    public List<PushSubscription> Devices { get; private set; } = [];
    public string VapidPublicKey { get; private set; } = "";
    [TempData] public string? Flash { get; set; }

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
        var userId = users.GetUserId(User)!;
        Devices = await db.Set<PushSubscription>().AsNoTracking().Where(s => s.UserId == userId).OrderBy(s => s.CreatedAt).ToListAsync(ct);
        VapidPublicKey = await config.EnsureVapidAsync(ct);
    }

    public sealed record SubscriptionInput(string? Endpoint, SubscriptionKeys? Keys, string? Device);
    public sealed record SubscriptionKeys(string? P256dh, string? Auth);

    /// <summary>Stores the browser's push subscription (called by the page's script, CSRF-protected).</summary>
    public async Task<IActionResult> OnPostSubscribeAsync([FromBody] SubscriptionInput input, CancellationToken ct)
    {
        var userId = users.GetUserId(User)!;
        if (!Valid(input, out var error)) return BadRequest(new { error });
        var existing = await db.Set<PushSubscription>().FirstOrDefaultAsync(s => s.Endpoint == input.Endpoint, ct);
        if (existing is null)
        {
            if (await db.Set<PushSubscription>().CountAsync(s => s.UserId == userId, ct) >= MaxDevices)
                return BadRequest(new { error = $"You already have {MaxDevices} devices. Remove one first." });
            db.Add(new PushSubscription
            {
                UserId = userId, Endpoint = input.Endpoint!, P256dh = input.Keys!.P256dh!, Auth = input.Keys.Auth!,
                DeviceLabel = Label(input.Device), CreatedAt = clock.GetUtcNow(),
            });
        }
        else
        {
            existing.UserId = userId;
            existing.P256dh = input.Keys!.P256dh!;
            existing.Auth = input.Keys.Auth!;
            existing.DeviceLabel = Label(input.Device);
        }
        audit.Add(db, "push.subscribe", "ok", User.Identity!.Name, detail: Label(input.Device));
        await db.SaveChangesAsync(ct);
        return new JsonResult(new { ok = true });
    }

    private bool Valid(SubscriptionInput input, out string? error)
    {
        error = null;
        if (!Uri.TryCreate(input.Endpoint, UriKind.Absolute, out var uri) || input.Endpoint!.Length > 2000
            || (uri.Scheme != Uri.UriSchemeHttps && !channelOptions.Value.AllowInsecurePushEndpoints))
            error = "The browser returned an invalid push endpoint.";
        else if (!DecodesTo(input.Keys?.P256dh, 65) || !DecodesTo(input.Keys?.Auth, 16))
            error = "The browser returned invalid push keys.";
        return error is null;
    }

    private static bool DecodesTo(string? value, int length)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 200) return false;
        try { return Base64Url.DecodeFromChars(value).Length == length; } catch (FormatException) { return false; }
    }

    private static string? Label(string? device) => device?.Trim() is { Length: > 0 } d ? d[..Math.Min(d.Length, 80)] : null;

    public async Task<IActionResult> OnPostRemoveDeviceAsync(Guid id, CancellationToken ct)
    {
        var userId = users.GetUserId(User)!;
        await db.Set<PushSubscription>().Where(s => s.Id == id && s.UserId == userId).ExecuteDeleteAsync(ct);
        audit.Add(db, "push.unsubscribe", "ok", User.Identity!.Name);
        await db.SaveChangesAsync(ct);
        Flash = "Device removed.";
        return Redirect("/inbox");
    }

    public async Task<IActionResult> OnPostTestPushAsync(CancellationToken ct)
    {
        var userId = users.GetUserId(User)!;
        if (!await db.Set<PushSubscription>().AnyAsync(s => s.UserId == userId, ct))
        {
            Flash = "Turn on push on this device first.";
            return Redirect("/inbox");
        }
        var now = clock.GetUtcNow();
        db.Outbox.Add(new OutboxMessage
        {
            DedupKey = $"test:{Guid.CreateVersion7():N}:webpush:{userId}", Channel = Channels.WebPush, Destination = userId,
            ProjectId = Guid.Empty, Kind = "test", Title = "Project Monitor test", Body = "Push notifications work on this device.",
            Link = "/inbox", CreatedAt = now, NextAttemptAt = now,
        });
        await db.SaveChangesAsync(ct);
        Flash = "Test push queued to all your devices.";
        return Redirect("/inbox");
    }
}
