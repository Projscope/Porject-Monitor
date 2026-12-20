using System.Globalization;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ProjectMonitor.Core.Data;
using ProjectMonitor.Core.Notifications;
using ProjectMonitor.Core.Security;

namespace ProjectMonitor.Core.AiAccess;

public sealed class AiAccessOptions
{
    /// <summary>Per-IP escalating lockout for failed token attempts (separate from dashboard sign-in).</summary>
    public EscalatingLockoutOptions Lockout { get; set; } = new();
    /// <summary>Requests per minute per token across /api/v1 and /mcp.</summary>
    public int RequestsPerMinute { get; set; } = 60;
}

/// <summary>The lockout used for AI tokens: its own counters and settings (AiAccess:Lockout).</summary>
public sealed class AiLockout(IOptions<AiAccessOptions> options, TimeProvider clock)
{
    public const string Category = "ai";
    public EscalatingLockout Inner { get; } = new(options.Value.Lockout, clock);
}

public static class AiClaims
{
    public const string TokenKey = "pm:token";
    public const string TokenId = "pm:token-id";
    public const string Project = "pm:project";
    public const string Scope = "pm:scope";
}

/// <summary>
/// Authentication scheme "AiToken" for /api/v1 and /mcp. Parses <c>Authorization: Bearer pm_…</c>, verifies the
/// secret's hash in constant time and checks expiry and revocation. Every failure gets the same 401; the reason
/// goes only to the audit log. A request without a bearer token gets 401 but does not count as a failure
/// (MCP clients probe before authenticating). Three failures from one IP lock it out for n × 5 min (429).
/// </summary>
public sealed class AiTokenAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory loggerFactory,
    UrlEncoder encoder,
    AppDbContext db,
    AiLockout lockout,
    AuditLog audit,
    NotificationRouting routing,
    TimeProvider clock) : AuthenticationHandler<AuthenticationSchemeOptions>(options, loggerFactory, encoder)
{
    public const string Scheme = "AiToken";
    public const string Policy = "AiAccess";
    private const string RetryAfterKey = "pm.ai.retry-after";
    private static readonly byte[] DummyHash = AiTokenFormat.Hash("timing-equalizer");

    public static string Transport(HttpRequest request) => request.Path.StartsWithSegments("/mcp") ? "mcp" : "api";
    public static string ClientIp(HttpContext ctx) => ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        string? header = Request.Headers.Authorization;
        if (string.IsNullOrEmpty(header) || !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return AuthenticateResult.NoResult();

        var ip = ClientIp(Context);
        var transport = Transport(Request);
        if (lockout.Inner.RetryAfter(AiLockout.Category, ip) is { } wait)
        {
            // Locked: no token lookup or hashing at all.
            Context.Items[RetryAfterKey] = wait;
            return AuthenticateResult.Fail("source locked");
        }

        var now = clock.GetUtcNow();
        var presented = header["Bearer ".Length..].Trim();
        AiToken? token = null;
        string? reason;
        string? tokenId = null;
        if (!AiTokenFormat.TryParse(presented, out var parsedId, out var secret))
        {
            AiTokenFormat.Verify("x", DummyHash);
            reason = "malformed";
        }
        else
        {
            tokenId = parsedId;
            token = await db.Set<AiToken>().AsNoTracking().FirstOrDefaultAsync(t => t.TokenId == parsedId, Context.RequestAborted);
            var secretOk = AiTokenFormat.Verify(secret, token?.SecretHash ?? DummyHash);
            reason = token is null ? "unknown-token"
                : !secretOk ? "wrong-secret"
                : token.RevokedAt is not null ? "revoked"
                : token.ExpiresAt <= now ? "expired"
                : null;
        }

        if (reason is not null)
        {
            var started = lockout.Inner.RecordFailure(AiLockout.Category, ip);
            audit.Add(db, "ai.auth", "failed", tokenId is null ? null : $"token:{tokenId}", ip, detail: $"{reason} via {transport}");
            if (started is { } d)
            {
                audit.Add(db, "ai.ip-lockout", "locked", null, ip, detail: $"{d.TotalMinutes:0} min via {transport}");
                await LockoutAlerts.EnqueueAsync(db, routing, "AI access lockout",
                    $"Repeated invalid AI-access tokens locked source {ip} for {d.TotalMinutes:0} minutes.", "/settings/ai-access", now, Context.RequestAborted);
                Logger.LogWarning("AI-access source locked for {Minutes} min after repeated invalid tokens", d.TotalMinutes);
            }
            await db.SaveChangesAsync(Context.RequestAborted);
            return AuthenticateResult.Fail("invalid token");
        }

        lockout.Inner.RecordSuccess(AiLockout.Category, ip);
        if (token!.LastUsedAt is null || now - token.LastUsedAt > TimeSpan.FromMinutes(1) || token.LastUsedTransport != transport || token.LastUsedIp != ip)
            await db.Set<AiToken>().Where(t => t.Id == token.Id).ExecuteUpdateAsync(s => s
                .SetProperty(t => t.LastUsedAt, now).SetProperty(t => t.LastUsedIp, ip).SetProperty(t => t.LastUsedTransport, transport), Context.RequestAborted);

        var claims = new List<Claim>
        {
            new(ClaimTypes.Name, $"token:{token.TokenId}"),
            new(AiClaims.TokenKey, token.Id.ToString()),
            new(AiClaims.TokenId, token.TokenId),
        };
        claims.AddRange(token.ProjectIds.Select(p => new Claim(AiClaims.Project, p.ToString())));
        claims.AddRange(token.Scopes.Select(s => new Claim(AiClaims.Scope, s)));
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme));
        return AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme));
    }

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.Headers.CacheControl = "no-store";
        if (Context.Items[RetryAfterKey] is TimeSpan wait)
        {
            Response.StatusCode = StatusCodes.Status429TooManyRequests;
            Response.Headers.RetryAfter = Math.Ceiling(wait.TotalSeconds).ToString(CultureInfo.InvariantCulture);
            await Response.WriteAsJsonAsync(new { title = "Too many failed attempts", status = 429, detail = "Too many invalid tokens from this address. Try again later." },
                (System.Text.Json.JsonSerializerOptions?)null, "application/problem+json");
            return;
        }
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = "Bearer realm=\"project-monitor\"";
        await Response.WriteAsJsonAsync(new { title = "Unauthorized", status = 401, detail = "Send a valid AI-access token as Authorization: Bearer pm_…" },
            (System.Text.Json.JsonSerializerOptions?)null, "application/problem+json");
    }

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    }
}

/// <summary>Queues a security alert for administrators (inbox plus any security-alert routes).</summary>
public static class LockoutAlerts
{
    public static async Task EnqueueAsync(AppDbContext db, NotificationRouting routing, string title, string body, string link, DateTimeOffset now, CancellationToken ct)
    {
        // Each lockout is its own event; the event id keeps two lockouts in one second from colliding.
        var eventId = Guid.CreateVersion7();
        foreach (var (channel, destination) in await routing.DestinationsAsync(db, null, "lockout", ct))
            db.Outbox.Add(new OutboxMessage
            {
                DedupKey = $"lockout:{eventId}:{channel}:{destination}",
                Channel = channel,
                Destination = destination,
                ProjectId = Guid.Empty,
                Kind = "lockout",
                Urgent = true,
                Title = title,
                Body = body,
                Link = link,
                CreatedAt = now,
                NextAttemptAt = now,
            });
    }
}
