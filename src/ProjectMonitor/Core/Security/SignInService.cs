using Microsoft.AspNetCore.Identity;
using ProjectMonitor.Core.Data;
using ProjectMonitor.Core.Notifications;

namespace ProjectMonitor.Core.Security;

public enum SignInOutcome { Succeeded, Failed, SourceLocked }

public sealed record SignInAttempt(SignInOutcome Outcome, TimeSpan? RetryAfter = null);

/// <summary>
/// Password sign-in with the escalating lockout, enforced per source IP (in memory) and per account
/// (Identity's LockoutEnd, persisted, so it survives restarts). The caller shows one generic message for
/// unknown users, wrong passwords and locked accounts.
/// </summary>
public sealed class SignInService(
    AppDbContext db,
    UserManager<AppUser> users,
    SignInManager<AppUser> signIn,
    EscalatingLockout ipLockout,
    AuditLog audit,
    NotificationRouting routing,
    TimeProvider clock,
    ILogger<SignInService> log)
{
    public const string Category = "signin";
    private static readonly PasswordHasher<AppUser> TimingHasher = new();
    private static readonly string TimingHash = TimingHasher.HashPassword(new AppUser(), Guid.NewGuid().ToString());

    public async Task<SignInAttempt> PasswordSignInAsync(string userName, string password, bool remember, string ip, CancellationToken ct)
    {
        if (ipLockout.RetryAfter(Category, ip) is { } wait)
        {
            audit.Add(db, "signin", "ip-locked", userName, ip);
            await db.SaveChangesAsync(ct);
            return new(SignInOutcome.SourceLocked, wait);
        }

        var now = clock.GetUtcNow();
        var user = await users.FindByNameAsync(userName.Trim());
        if (user is null)
        {
            TimingHasher.VerifyHashedPassword(new AppUser(), TimingHash, password); // similar timing to a real check
            return await FailAsync(userName, ip, "unknown-user", ct);
        }

        if (user.LastFailedSignInAt is { } lastFail && now - lastFail > ipLockout.Options.QuietReset && user.LockoutCount > 0)
        {
            user.LockoutCount = 0;
            await users.UpdateAsync(user);
        }

        if (await users.IsLockedOutAsync(user))
            return await FailAsync(userName, ip, "account-locked", ct);

        var result = await signIn.PasswordSignInAsync(user, password, remember, lockoutOnFailure: true);
        if (result.Succeeded)
        {
            ipLockout.RecordSuccess(Category, ip);
            audit.Add(db, "signin", "ok", user.UserName, ip);
            await db.SaveChangesAsync(ct);
            return new(SignInOutcome.Succeeded);
        }

        user = (await users.FindByIdAsync(user.Id))!;
        user.LastFailedSignInAt = now;
        if (result.IsLockedOut)
        {
            // Identity just locked the account after 3 failures; replace its fixed duration with n × base.
            user.LockoutCount++;
            var duration = ipLockout.Options.DurationFor(user.LockoutCount);
            await users.UpdateAsync(user);
            await users.SetLockoutEndDateAsync(user, now + duration);
            audit.Add(db, "signin.account-lockout", "locked", user.UserName, ip, detail: $"lockout {user.LockoutCount}, {duration.TotalMinutes:0} min");
            await NotifyLockoutAsync(user.UserName!, duration, now, ct);
            log.LogWarning("Account locked for {Minutes} min after repeated failed sign-ins (lockout {N})", duration.TotalMinutes, user.LockoutCount);
        }
        else await users.UpdateAsync(user);

        return await FailAsync(userName, ip, "wrong-password", ct);
    }

    private async Task<SignInAttempt> FailAsync(string userName, string ip, string reason, CancellationToken ct)
    {
        var started = ipLockout.RecordFailure(Category, ip);
        audit.Add(db, "signin", "failed", userName.Length > 100 ? userName[..100] : userName, ip, detail: reason);
        if (started is { } d)
        {
            audit.Add(db, "signin.ip-lockout", "locked", null, ip, detail: $"{d.TotalMinutes:0} min");
            await NotifyLockoutAsync($"source {ip}", d, clock.GetUtcNow(), ct);
        }
        await db.SaveChangesAsync(ct);
        return new(SignInOutcome.Failed);
    }

    private async Task NotifyLockoutAsync(string subject, TimeSpan duration, DateTimeOffset now, CancellationToken ct)
    {
        // Each lockout is its own event, written once in this request's save; the event id keeps two lockouts
        // of the same subject within one second (possible after an unlock) from colliding.
        var eventId = Guid.CreateVersion7();
        foreach (var (channel, destination) in await routing.DestinationsAsync(db, null, "lockout", ct))
        {
            db.Outbox.Add(new OutboxMessage
            {
                DedupKey = $"lockout:{eventId}:{channel}:{destination}",
                Channel = channel,
                Destination = destination,
                ProjectId = Guid.Empty,
                Kind = "lockout",
                Urgent = true,
                Title = "Sign-in lockout",
                Body = $"Repeated failed sign-ins locked {subject} for {duration.TotalMinutes:0} minutes.",
                Link = "/settings/security",
                CreatedAt = now,
                NextAttemptAt = now,
            });
        }
    }

    /// <summary>Clears an account lockout (Settings → Security, or the CLI unlock command).</summary>
    public static async Task<bool> UnlockAccountAsync(UserManager<AppUser> users, string userName)
    {
        var user = await users.FindByNameAsync(userName);
        if (user is null) return false;
        await users.SetLockoutEndDateAsync(user, null);
        await users.ResetAccessFailedCountAsync(user);
        user.LockoutCount = 0;
        await users.UpdateAsync(user);
        return true;
    }
}
