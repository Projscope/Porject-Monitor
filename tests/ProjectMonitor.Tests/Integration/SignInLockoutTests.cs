using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ProjectMonitor.Core.Data;
using ProjectMonitor.Core.Security;

namespace ProjectMonitor.Tests.Integration;

[Collection("pg")]
public class SignInLockoutTests(PostgresServer pg)
{
    [Fact]
    public async Task Three_failures_lock_account_and_source_escalating_n_times_base()
    {
        await using var app = new TestApp(await pg.CreateDatabaseAsync());
        var password = Convert.ToBase64String(RandomNumberGenerator.GetBytes(18));   // generated test credential
        await using (var scope = app.Scope())
        {
            var created = await scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>()
                .CreateAsync(new AppUser { UserName = "tester" }, password);
            Assert.True(created.Succeeded);
        }

        async Task<SignInAttempt> Attempt(string user, string pw, string ip)
        {
            await using var scope = app.Scope();
            var sp = scope.ServiceProvider;
            sp.GetRequiredService<IHttpContextAccessor>().HttpContext = new DefaultHttpContext { RequestServices = sp };
            return await sp.GetRequiredService<SignInService>().PasswordSignInAsync(user, pw, false, ip, CancellationToken.None);
        }
        Task<AppUser> User() => app.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.UserName == "tester"));

        // Three wrong passwords from one source: the account and the source are locked for 1 × 5 min.
        for (var i = 0; i < 3; i++) Assert.Equal(SignInOutcome.Failed, (await Attempt("tester", "wrong-" + i, "203.0.113.1")).Outcome);
        var user = await User();
        Assert.Equal(1, user.LockoutCount);
        Assert.Equal(app.Clock.GetUtcNow() + TimeSpan.FromMinutes(5), user.LockoutEnd!.Value, TimeSpan.FromSeconds(1));

        var fromLockedSource = await Attempt("tester", password, "203.0.113.1");
        Assert.Equal(SignInOutcome.SourceLocked, fromLockedSource.Outcome);
        Assert.InRange(fromLockedSource.RetryAfter!.Value, TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(5));

        // The right password from another source still fails while the account is locked, with the same generic outcome.
        Assert.Equal(SignInOutcome.Failed, (await Attempt("tester", password, "198.51.100.7")).Outcome);
        Assert.Equal(SignInOutcome.Failed, (await Attempt("nobody", "whatever-123", "198.51.100.8")).Outcome);

        // The lockout expires; three more failures (new source) give lockout 2 = 2 × 5 min.
        await using (var scope = app.Scope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
            await users.SetLockoutEndDateAsync((await users.FindByNameAsync("tester"))!, DateTimeOffset.UtcNow.AddSeconds(-1));
        }
        for (var i = 0; i < 3; i++) await Attempt("tester", "wrong-again-" + i, "192.0.2.50");
        user = await User();
        Assert.Equal(2, user.LockoutCount);
        Assert.Equal(app.Clock.GetUtcNow() + TimeSpan.FromMinutes(10), user.LockoutEnd!.Value, TimeSpan.FromSeconds(1));

        // The CLI / Security-page unlock clears it; the next correct sign-in works.
        await using (var scope = app.Scope())
            Assert.True(await SignInService.UnlockAccountAsync(scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>(), "tester"));
        Assert.Equal(SignInOutcome.Succeeded, (await Attempt("tester", password, "198.51.100.9")).Outcome);
        Assert.Equal(0, (await User()).LockoutCount);

        // Everything is audited and nothing in the audit log or outbox contains the password.
        var audit = await app.WithDbAsync(db => db.Audit.AsNoTracking().ToListAsync());
        Assert.Contains(audit, a => a.Action == "signin.account-lockout");
        Assert.Contains(audit, a => a.Action == "signin.ip-lockout");
        Assert.Contains(audit, a => a.Action == "signin" && a.Outcome == "ok");
        Assert.DoesNotContain(audit, a => $"{a.Actor}|{a.Detail}".Contains(password));
        var outbox = await app.WithDbAsync(db => db.Outbox.AsNoTracking().ToListAsync());
        Assert.Contains(outbox, m => m.Title == "Sign-in lockout");
        Assert.DoesNotContain(outbox, m => $"{m.Title}|{m.Body}".Contains(password));
    }
}
