using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ProjectMonitor.Core.Data;

namespace ProjectMonitor.Core.Notifications.WebPush;

/// <summary>
/// Sends one notification to every device a user subscribed. Subscriptions the push service reports as gone
/// (HTTP 404/410) are deleted. A row counts as delivered once at least one device accepted it.
/// </summary>
public sealed class WebPushChannel(
    AppDbContext db,
    ChannelConfig config,
    IHttpClientFactory http,
    IOptions<AppOptions> app,
    IOptions<ChannelOptions> options,
    TimeProvider clock,
    ILogger<WebPushChannel> log) : INotificationChannel
{
    public const string HttpClientName = "webpush";
    public string Name => Channels.WebPush;

    public async Task SendAsync(OutboxMessage message, CancellationToken ct)
    {
        var secrets = await config.SecretsAsync<WebPushSecrets>(Channels.WebPush, ct)
                      ?? throw new DeliveryAbandonedException("Web Push keys are not set up");
        var publicKey = (await config.GetAsync(Channels.WebPush, ct))!.PublicInfo!;
        var subscriptions = await db.Set<PushSubscription>().Where(s => s.UserId == message.Destination).ToListAsync(ct);
        if (subscriptions.Count == 0) throw new DeliveryAbandonedException("no subscribed devices");

        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            title = message.Title,
            body = message.Body,
            url = app.Value.Link(message.Link),
            tag = message.IncidentId is { } id ? $"incident-{id:N}" : message.Kind,
            urgent = message.Urgent,
        });
        var subject = options.Value.WebPushSubject
                      ?? (app.Value.PublicUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? app.Value.PublicUrl : "mailto:admin@localhost");

        var client = http.CreateClient(HttpClientName);
        int delivered = 0, removed = 0;
        Exception? lastFailure = null;
        TimeSpan? retryAfter = null;

        foreach (var sub in subscriptions)
        {
            if (!Uri.TryCreate(sub.Endpoint, UriKind.Absolute, out var endpoint)
                || (endpoint.Scheme != Uri.UriSchemeHttps && !options.Value.AllowInsecurePushEndpoints))
            {
                db.Remove(sub);
                removed++;
                continue;
            }
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
                {
                    Content = new ByteArrayContent(WebPushCrypto.Encrypt(payload, sub.P256dh, sub.Auth)),
                };
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                request.Content.Headers.ContentEncoding.Add("aes128gcm");
                request.Headers.TryAddWithoutValidation("TTL", message.Urgent ? "86400" : "3600");
                request.Headers.TryAddWithoutValidation("Urgency", message.Urgent ? "high" : "normal");
                request.Headers.TryAddWithoutValidation("Authorization",
                    WebPushCrypto.VapidAuthorization(sub.Endpoint, subject, publicKey, secrets.PrivateKey, clock.GetUtcNow()));

                using var response = await client.SendAsync(request, ct);
                switch (response.StatusCode)
                {
                    case HttpStatusCode.Created or HttpStatusCode.OK or HttpStatusCode.Accepted:
                        sub.LastSuccessAt = clock.GetUtcNow();
                        delivered++;
                        break;
                    case HttpStatusCode.NotFound or HttpStatusCode.Gone:
                        db.Remove(sub);   // the browser unsubscribed or the subscription expired
                        removed++;
                        break;
                    case HttpStatusCode.TooManyRequests:
                        retryAfter = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(1);
                        break;
                    case HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.BadRequest or HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized:
                        log.LogWarning("Push service refused a notification with {Status}", (int)response.StatusCode);
                        lastFailure = new DeliveryAbandonedException($"push service returned {(int)response.StatusCode}");
                        break;
                    default:
                        lastFailure = new HttpRequestException($"push service returned {(int)response.StatusCode}");
                        break;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                lastFailure = ex;
            }
        }
        await db.SaveChangesAsync(ct);
        if (removed > 0) log.LogInformation("Removed {Count} expired push subscription(s)", removed);

        if (delivered > 0) return;
        if (retryAfter is { } wait) throw new ChannelRateLimitedException(wait);
        if (lastFailure is not null) throw lastFailure is DeliveryAbandonedException ? lastFailure : new HttpRequestException("push delivery failed", lastFailure);
        throw new DeliveryAbandonedException("no subscribed devices left");
    }
}
