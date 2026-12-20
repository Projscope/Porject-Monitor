using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ProjectMonitor.Core.Data;
using ProjectMonitor.Core.Incidents;
using ProjectMonitor.Core.Notifications;
using ProjectMonitor.Core.Notifications.Chat;
using ProjectMonitor.Core.Projects;
using ProjectMonitor.Core.Security;

namespace ProjectMonitor.Tests.Integration;

/// <summary>Setup shared by the channel scenarios.</summary>
internal static class Kit
{
    public static readonly CancellationToken Ct = CancellationToken.None;

    public static Task<Project> ProjectAsync(TestApp app) => MonitoringLoopTests.RegisterAsync(app, new Uri("https://site.test/"));

    public static async Task<AppUser> UserAsync(TestApp app, string name, bool admin, string password = "correct horse battery staple 1")
    {
        await using var scope = app.Scope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var user = new AppUser { UserName = name, IsAdministrator = admin };
        var result = await users.CreateAsync(user, password);
        Assert.True(result.Succeeded, string.Join("; ", result.Errors.Select(e => e.Description)));
        return user;
    }

    public static Task LinkAsync(TestApp app, string channel, string externalId, AppUser user) => app.WithDbAsync(async db =>
    {
        db.Add(new ChatLink { Channel = channel, ExternalUserId = externalId, UserId = user.Id, CreatedAt = app.Clock.GetUtcNow(), CreatedBy = "test" });
        return await db.SaveChangesAsync();
    });

    public static Task RouteAsync(TestApp app, Guid? projectId, string channel, string destination) => app.WithDbAsync(async db =>
    {
        db.Add(new NotificationRoute { ProjectId = projectId, Channel = channel, Destination = destination, CreatedAt = app.Clock.GetUtcNow() });
        return await db.SaveChangesAsync();
    });

    public static async Task ConfigureAsync<T>(TestApp app, string channel, T secrets) where T : class
    {
        await using var scope = app.Scope();
        await scope.ServiceProvider.GetRequiredService<ChannelConfig>().SaveAsync(channel, secrets, "test", Ct);
    }

    public static async Task<Incident> OpenIncidentAsync(TestApp app, Project project, string path = "/pricing.html")
    {
        await using var scope = app.Scope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = app.Clock.GetUtcNow();
        var resource = Guid.NewGuid();
        var incident = await scope.ServiceProvider.GetRequiredService<IncidentService>().RecordFailureAsync(db, new FailureSignal(
            project.Id, "page-monitoring", $"page:{resource}", $"{path} returns HTTP 500", resource, path, "HTTP 500", "HTTP 200",
            now, now.AddMinutes(-10), now.AddMinutes(-1), 3), Ct);
        await db.SaveChangesAsync(Ct);
        return incident;
    }

    public static async Task RecoverAsync(TestApp app, Incident incident)
    {
        await using var scope = app.Scope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var resource = await db.Set<IncidentResource>().Where(r => r.IncidentId == incident.Id).Select(r => r.ResourceId).SingleAsync();
        await scope.ServiceProvider.GetRequiredService<IncidentService>().RecordRecoveryAsync(db, incident.ProjectId, resource, app.Clock.GetUtcNow(), Ct);
        await db.SaveChangesAsync(Ct);
    }

    public static async Task<int> RemindAsync(TestApp app)
    {
        await using var scope = app.Scope();
        return await scope.ServiceProvider.GetRequiredService<IncidentService>()
            .EnqueueRemindersAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), Ct);
    }

    public static Task<Incident> IncidentAsync(TestApp app, Guid id) =>
        app.WithDbAsync(db => db.Incidents.AsNoTracking().Include(i => i.Events).SingleAsync(i => i.Id == id));

    public static Task<List<OutboxMessage>> OutboxAsync(TestApp app, string channel) =>
        app.WithDbAsync(db => db.Outbox.AsNoTracking().Where(o => o.Channel == channel).OrderBy(o => o.Id).ToListAsync());

    public static Task<List<AuditEntry>> AuditAsync(TestApp app, string action) =>
        app.WithDbAsync(db => db.Audit.AsNoTracking().Where(a => a.Action == action).OrderBy(a => a.Id).ToListAsync());

    /// <summary>Signs in through the real login form and returns a client carrying the auth cookie.</summary>
    public static async Task<HttpClient> SignInAsync(TestApp app, string user, string password = "correct horse battery staple 1")
    {
        var client = app.CreateClient();
        var form = await client.GetStringAsync("/account/login");
        var response = await client.PostAsync("/account/login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["UserName"] = user, ["Password"] = password, ["__RequestVerificationToken"] = Token(form),
        }));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return client;
    }

    public static string Token(string html) =>
        Regex.Match(html, "name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"").Groups[1].Value;
}

/// <summary>
/// Acceptance scenario 11: two-way chat. Alerts post with buttons, the buttons and /status work for linked
/// users only and within their project access, and every state change edits the original message.
/// </summary>
[Collection("pg")]
public class TwoWayChatTests(PostgresServer pg)
{
    [Fact]
    public async Task Telegram_buttons_acknowledge_for_linked_users_only_and_the_message_is_edited_in_place()
    {
        await using var tg = await FakeTelegram.CreateAsync();
        await using var app = new TestApp(await pg.CreateDatabaseAsync(), settings: new Dictionary<string, string?> { ["Channels:TelegramApiBaseUrl"] = tg.BaseUrl });
        var project = await Kit.ProjectAsync(app);
        var alice = await Kit.UserAsync(app, "alice", admin: true);
        var bob = await Kit.UserAsync(app, "bob", admin: false);            // linked, but not a member of the project
        await Kit.ConfigureAsync(app, Channels.Telegram, new TelegramSecrets(FakeTelegram.Token));
        await Kit.RouteAsync(app, project.Id, Channels.Telegram, "-100200");
        await Kit.LinkAsync(app, Channels.Telegram, "111", alice);
        await Kit.LinkAsync(app, Channels.Telegram, "222", bob);
        var listener = app.Hosted<TelegramListener>();

        // Opening posts one message with both buttons.
        var incident = await Kit.OpenIncidentAsync(app, project);
        await app.Worker.DeliverOutboxAsync(Kit.Ct);
        var (messageId, posted) = Assert.Single(tg.Messages);
        Assert.Equal("-100200", posted.ChatId);
        Assert.StartsWith("🔴 INC-001 · Open", posted.Text);
        Assert.Contains("https://pm.test/p/" + project.Slug + "/incidents/1", posted.Text);
        Assert.Equal([$"ack:{incident.Id:N}", $"mute:{incident.Id:N}"], FakeTelegram.Buttons(posted.Markup));

        // An unknown account, a linked user without access, then Alice press Acknowledge.
        tg.EnqueueButton(333, $"ack:{incident.Id:N}", "mallory");
        tg.EnqueueButton(222, $"ack:{incident.Id:N}", "bob");
        tg.EnqueueButton(111, $"ack:{incident.Id:N}", "alice");
        Assert.Equal(3, await listener.PollOnceAsync(Kit.Ct, timeoutSeconds: 0));
        Assert.Equal(0, await listener.PollOnceAsync(Kit.Ct, timeoutSeconds: 0));    // the cursor was stored: nothing is handled twice

        var answers = tg.CallsTo("answerCallbackQuery").ToList();
        Assert.Equal(3, answers.Count);
        Assert.False(answers[0].TryGetProperty("text", out _));                    // ignored: no reply text for strangers
        Assert.Equal("You don't have access to that project.", answers[1].GetProperty("text").GetString());
        Assert.Equal("INC-001 acknowledged. Checks keep running.", answers[2].GetProperty("text").GetString());

        var acked = await Kit.IncidentAsync(app, incident.Id);
        Assert.Equal(IncidentStatus.Acknowledged, acked.Status);
        Assert.Equal("alice", acked.AcknowledgedBy);
        Assert.Contains(acked.Events, e => e.Type == "acknowledged" && e.Actor == "alice" && e.Channel == "telegram");
        Assert.Equal("unlinked", Assert.Single(await Kit.AuditAsync(app, "chat.acknowledge")).Outcome);
        Assert.Equal(["forbidden", "ok"], (await Kit.AuditAsync(app, "incident.acknowledge")).Select(a => a.Outcome));

        // The acknowledgement edits the original message instead of posting a new one.
        await app.Worker.DeliverOutboxAsync(Kit.Ct);
        var edited = Assert.Single(tg.Messages).Value;
        Assert.Equal(messageId, Assert.Single(tg.Messages).Key);
        Assert.StartsWith("🟡 INC-001 · Acknowledged", edited.Text);
        Assert.Contains("Acknowledged by alice via telegram", edited.Text);
        Assert.Equal([$"mute:{incident.Id:N}"], FakeTelegram.Buttons(edited.Markup));

        // Recovery edits it again and removes the buttons.
        app.Clock.Advance(TimeSpan.FromMinutes(5));
        await Kit.RecoverAsync(app, incident);
        await app.Worker.DeliverOutboxAsync(Kit.Ct);
        var recovered = Assert.Single(tg.Messages).Value;
        Assert.StartsWith("✅ INC-001 · Recovered", recovered.Text);
        Assert.Contains("acknowledged by alice via telegram", recovered.Text);
        Assert.Empty(FakeTelegram.Buttons(recovered.Markup));
        Assert.Single(tg.CallsTo("sendMessage"));
    }

    [Fact]
    public async Task Telegram_status_answers_linked_users_in_private_only()
    {
        await using var tg = await FakeTelegram.CreateAsync();
        await using var app = new TestApp(await pg.CreateDatabaseAsync(), settings: new Dictionary<string, string?> { ["Channels:TelegramApiBaseUrl"] = tg.BaseUrl });
        var project = await Kit.ProjectAsync(app);
        var alice = await Kit.UserAsync(app, "alice", admin: false);
        await app.WithDbAsync(async db => { db.Add(new ProjectMember { ProjectId = project.Id, UserId = alice.Id, AddedAt = app.Clock.GetUtcNow() }); return await db.SaveChangesAsync(); });
        await Kit.ConfigureAsync(app, Channels.Telegram, new TelegramSecrets(FakeTelegram.Token));
        await Kit.LinkAsync(app, Channels.Telegram, "111", alice);
        await Kit.OpenIncidentAsync(app, project);

        tg.EnqueueText(111, 111, "private", "/status");
        tg.EnqueueText(111, -100200, "group", "/status@pm_test_bot");
        tg.EnqueueText(333, 333, "private", "/status");                        // not linked: ignored
        tg.EnqueueText(111, 111, "private", "hello");                          // not a command
        Assert.Equal(4, await app.Hosted<TelegramListener>().PollOnceAsync(Kit.Ct, timeoutSeconds: 0));

        var replies = tg.CallsTo("sendMessage").ToList();
        Assert.Equal(2, replies.Count);
        var status = replies.Single(r => r.GetProperty("chat_id").GetInt64() == 111).GetProperty("text").GetString()!;
        Assert.Contains("Fixture: 1 open incident", status);
        Assert.Contains("INC-001 /pricing.html returns HTTP 500", status);
        Assert.Contains("Dashboard: https://pm.test", status);
        Assert.Equal("For privacy, send /status to me in a private chat.",
            replies.Single(r => r.GetProperty("chat_id").GetInt64() == -100200).GetProperty("text").GetString());
        Assert.Equal("unlinked", Assert.Single(await Kit.AuditAsync(app, "chat.status"), a => a.Outcome == "unlinked").Outcome);
    }

    [Fact]
    public async Task Reminders_repeat_until_acknowledged_mute_pauses_them_and_replies_thread_under_the_alert()
    {
        await using var tg = await FakeTelegram.CreateAsync();
        await using var app = new TestApp(await pg.CreateDatabaseAsync(), settings: new Dictionary<string, string?> { ["Channels:TelegramApiBaseUrl"] = tg.BaseUrl });
        var project = await Kit.ProjectAsync(app);
        var alice = await Kit.UserAsync(app, "alice", admin: true);
        await Kit.ConfigureAsync(app, Channels.Telegram, new TelegramSecrets(FakeTelegram.Token));
        await Kit.RouteAsync(app, project.Id, Channels.Telegram, "-100200");
        await Kit.LinkAsync(app, Channels.Telegram, "111", alice);
        var incident = await Kit.OpenIncidentAsync(app, project);
        await app.Worker.DeliverOutboxAsync(Kit.Ct);
        var original = Assert.Single(tg.Messages).Key;

        app.Clock.Advance(TimeSpan.FromMinutes(59));
        Assert.Equal(0, await Kit.RemindAsync(app));
        app.Clock.Advance(TimeSpan.FromMinutes(1));                            // default repeat: 60 minutes
        Assert.Equal(1, await Kit.RemindAsync(app));
        Assert.Equal(0, await Kit.RemindAsync(app));
        await app.Worker.DeliverOutboxAsync(Kit.Ct);
        var reply = tg.CallsTo("sendMessage").Last();
        Assert.Equal(original, reply.GetProperty("reply_parameters").GetProperty("message_id").GetInt64());
        Assert.StartsWith("⏰ INC-001 is still failing.", reply.GetProperty("text").GetString());

        // Mute 1h from chat: no reminder during the hour, then they resume.
        tg.EnqueueButton(111, $"mute:{incident.Id:N}", "alice");
        await app.Hosted<TelegramListener>().PollOnceAsync(Kit.Ct, timeoutSeconds: 0);
        await app.Worker.DeliverOutboxAsync(Kit.Ct);
        Assert.StartsWith("🔕 INC-001 · Open · muted until", tg.Messages[original].Text);
        Assert.Equal([$"ack:{incident.Id:N}"], FakeTelegram.Buttons(tg.Messages[original].Markup));
        app.Clock.Advance(TimeSpan.FromMinutes(59));
        Assert.Equal(0, await Kit.RemindAsync(app));
        app.Clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(1, await Kit.RemindAsync(app));

        // Acknowledged incidents get no more reminders.
        await using (var scope = app.Scope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.True(await scope.ServiceProvider.GetRequiredService<IncidentService>().AcknowledgeAsync(db, incident.Id, "alice", "web", Kit.Ct));
            await db.SaveChangesAsync();
        }
        app.Clock.Advance(TimeSpan.FromHours(3));
        Assert.Equal(0, await Kit.RemindAsync(app));
        var events = (await Kit.IncidentAsync(app, incident.Id)).Events.Select(e => e.Type).ToList();
        Assert.Equal(2, events.Count(e => e == "reminder"));
        Assert.Contains("muted", events);
    }

    [Fact]
    public async Task Slack_socket_mode_buttons_and_slash_status_work_for_linked_users()
    {
        await using var slack = await FakeSlack.CreateAsync();
        await using var app = new TestApp(await pg.CreateDatabaseAsync(), settings: new Dictionary<string, string?> { ["Channels:SlackApiBaseUrl"] = slack.ApiUrl });
        var project = await Kit.ProjectAsync(app);
        var alice = await Kit.UserAsync(app, "alice", admin: true);
        await Kit.ConfigureAsync(app, Channels.Slack, new SlackSecrets(FakeSlack.BotToken, FakeSlack.AppToken));
        await Kit.RouteAsync(app, project.Id, Channels.Slack, "C0ALERTS");
        await Kit.LinkAsync(app, Channels.Slack, "U0ALICE", alice);

        var incident = await Kit.OpenIncidentAsync(app, project);
        await app.Worker.DeliverOutboxAsync(Kit.Ct);
        var (ts, posted) = Assert.Single(slack.Messages);
        Assert.Equal("C0ALERTS", posted.Channel);
        Assert.Equal(["pm_ack", "pm_mute"], FakeSlack.ButtonActions(posted.Blocks));
        Assert.Contains("<https://pm.test/p/" + project.Slug + "/incidents/1|Open in Project Monitor>",
            posted.Blocks[0].GetProperty("text").GetProperty("text").GetString());

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var connection = app.Hosted<SlackListener>().RunConnectionAsync(stop.Token);
        await slack.Connected;

        // Mute from Slack: the incident is muted and the message loses its Mute button.
        var ack = await slack.SendEnvelopeAsync("interactive", FakeSlack.Button("U0ALICE", "pm_mute", incident.Id));
        Assert.Equal(JsonValueKind.Null, ack.GetProperty("payload").ValueKind);
        var muted = await Kit.IncidentAsync(app, incident.Id);
        Assert.Equal("alice", muted.MutedBy);
        Assert.Equal(app.Clock.GetUtcNow().AddHours(1), muted.MutedUntil);
        await app.Worker.DeliverOutboxAsync(Kit.Ct);
        Assert.Equal(["pm_ack"], FakeSlack.ButtonActions(slack.Messages[ts].Blocks));

        // /status is answered in the acknowledgement, which Slack shows only to the sender.
        var status = (await slack.SendEnvelopeAsync("slash_commands", FakeSlack.Slash("U0ALICE", "/status"))).GetProperty("payload");
        Assert.Equal("ephemeral", status.GetProperty("response_type").GetString());
        Assert.Contains("INC-001", status.GetProperty("text").GetString());
        var stranger = await slack.SendEnvelopeAsync("slash_commands", FakeSlack.Slash("U0EVE", "/status"));
        Assert.Equal(JsonValueKind.Null, stranger.GetProperty("payload").ValueKind);

        // A stranger's button press changes nothing; Alice's acknowledges.
        await slack.SendEnvelopeAsync("interactive", FakeSlack.Button("U0EVE", "pm_ack", incident.Id));
        Assert.Equal(IncidentStatus.Open, (await Kit.IncidentAsync(app, incident.Id)).Status);
        await slack.SendEnvelopeAsync("interactive", FakeSlack.Button("U0ALICE", "pm_ack", incident.Id));
        Assert.Equal(IncidentStatus.Acknowledged, (await Kit.IncidentAsync(app, incident.Id)).Status);
        await app.Worker.DeliverOutboxAsync(Kit.Ct);
        Assert.Single(slack.Messages);
        Assert.Contains("Acknowledged by alice via slack", slack.Messages[ts].Text);
        Assert.Empty(slack.CallsTo("chat.postEphemeral"));                     // nothing was refused for a linked user

        await slack.DisconnectAsync();
        Assert.True(await connection.WaitAsync(TimeSpan.FromSeconds(10)));
    }
}

/// <summary>
/// Acceptance scenario 12: one channel failing never delays the others, retries back off and respect rate
/// limits, expired push subscriptions are removed, and channel secrets never leave the server.
/// </summary>
[Collection("pg")]
public class ChannelIsolationTests(PostgresServer pg)
{
    [Fact]
    public async Task Telegram_outage_does_not_delay_push_or_inbox_and_retries_respect_backoff_and_rate_limits()
    {
        await using var tg = await FakeTelegram.CreateAsync();
        await using var push = await FakePush.CreateAsync();
        await using var app = new TestApp(await pg.CreateDatabaseAsync(), settings: new Dictionary<string, string?> { ["Channels:TelegramApiBaseUrl"] = tg.BaseUrl });
        var project = await Kit.ProjectAsync(app);
        var alice = await Kit.UserAsync(app, "alice", admin: true);
        using var device = new TestDevice();
        await app.WithDbAsync(async db =>
        {
            db.Add(new PushSubscription { UserId = alice.Id, Endpoint = push.Endpoint("phone"), P256dh = device.P256dh, Auth = device.AuthText, CreatedAt = app.Clock.GetUtcNow() });
            return await db.SaveChangesAsync();
        });
        await Kit.ConfigureAsync(app, Channels.Telegram, new TelegramSecrets(FakeTelegram.Token));
        await Kit.RouteAsync(app, project.Id, Channels.Telegram, "-100200");
        await Kit.RouteAsync(app, project.Id, Channels.WebPush, NotificationRoute.Members);
        tg.Mode = FakeMode.Down;

        var incident = await Kit.OpenIncidentAsync(app, project);
        var t0 = app.Clock.GetUtcNow();
        await app.Worker.DeliverOutboxAsync(Kit.Ct);

        // Push and inbox are delivered in the same round although Telegram is down.
        var request = Assert.Single(push.Requests);
        Assert.Equal("aes128gcm", request.Headers["content-encoding"]);
        Assert.Equal("high", request.Headers["urgency"]);
        Assert.StartsWith("vapid t=", request.Headers["authorization"]);
        var payload = device.Decrypt(request.Body);
        Assert.Equal("INC-001 opened: /pricing.html returns HTTP 500", payload.GetProperty("title").GetString());
        Assert.Equal($"https://pm.test/p/{project.Slug}/incidents/1", payload.GetProperty("url").GetString());
        Assert.Equal($"incident-{incident.Id:N}", payload.GetProperty("tag").GetString());
        Assert.NotNull(Assert.Single(await Kit.OutboxAsync(app, Channels.WebPush)).SentAt);
        Assert.NotNull(Assert.Single(await Kit.OutboxAsync(app, Channels.Inbox)).SentAt);

        var row = Assert.Single(await Kit.OutboxAsync(app, Channels.Telegram));
        Assert.Null(row.SentAt);
        Assert.Equal(1, row.Attempts);
        Assert.Equal("HttpRequestException", row.LastError);
        Assert.Equal(t0.AddSeconds(15), row.NextAttemptAt);

        // Not retried before the backoff expires.
        app.Clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(0, await app.Worker.DeliverOutboxAsync(Kit.Ct));

        // Rate limited: waits Telegram's retry_after and does not count as a failed attempt.
        tg.Mode = FakeMode.RateLimited;
        app.Clock.Advance(TimeSpan.FromSeconds(5));
        await app.Worker.DeliverOutboxAsync(Kit.Ct);
        row = Assert.Single(await Kit.OutboxAsync(app, Channels.Telegram));
        Assert.Equal(1, row.Attempts);
        Assert.Equal("rate limited", row.LastError);
        Assert.Equal(app.Clock.GetUtcNow().AddSeconds(7), row.NextAttemptAt);

        tg.Mode = FakeMode.Ok;
        app.Clock.Advance(TimeSpan.FromSeconds(7));
        Assert.Equal(1, await app.Worker.DeliverOutboxAsync(Kit.Ct));
        Assert.NotNull(Assert.Single(await Kit.OutboxAsync(app, Channels.Telegram)).SentAt);
        Assert.Single(tg.Messages);
    }

    [Fact]
    public async Task Expired_push_subscriptions_are_removed_and_other_devices_still_receive()
    {
        await using var push = await FakePush.CreateAsync();
        await using var app = new TestApp(await pg.CreateDatabaseAsync());
        var project = await Kit.ProjectAsync(app);
        var alice = await Kit.UserAsync(app, "alice", admin: true);
        using var oldPhone = new TestDevice();
        using var laptop = new TestDevice();
        await app.WithDbAsync(async db =>
        {
            db.Add(new PushSubscription { UserId = alice.Id, Endpoint = push.Endpoint("old"), P256dh = oldPhone.P256dh, Auth = oldPhone.AuthText, CreatedAt = app.Clock.GetUtcNow() });
            db.Add(new PushSubscription { UserId = alice.Id, Endpoint = push.Endpoint("laptop"), P256dh = laptop.P256dh, Auth = laptop.AuthText, CreatedAt = app.Clock.GetUtcNow() });
            return await db.SaveChangesAsync();
        });
        await Kit.RouteAsync(app, project.Id, Channels.WebPush, NotificationRoute.Members);
        push.Status["old"] = 410;

        var incident = await Kit.OpenIncidentAsync(app, project);
        await app.Worker.DeliverOutboxAsync(Kit.Ct);
        var subs = await app.WithDbAsync(db => db.Set<PushSubscription>().AsNoTracking().ToListAsync());
        var remaining = Assert.Single(subs);
        Assert.EndsWith("/push/laptop", remaining.Endpoint);
        Assert.NotNull(remaining.LastSuccessAt);
        Assert.Equal("INC-001 opened: /pricing.html returns HTTP 500",
            laptop.Decrypt(push.Requests.Single(r => r.Id == "laptop").Body).GetProperty("title").GetString());

        // When the last device is gone too, the notification is given up instead of retried for hours.
        push.Status["laptop"] = 404;
        app.Clock.Advance(TimeSpan.FromMinutes(5));
        await Kit.RecoverAsync(app, incident);
        await app.Worker.DeliverOutboxAsync(Kit.Ct);
        Assert.Empty(await app.WithDbAsync(db => db.Set<PushSubscription>().ToListAsync()));
        var resolved = (await Kit.OutboxAsync(app, Channels.WebPush)).Last();
        Assert.Null(resolved.SentAt);
        Assert.Equal(OutboxDispatcher.MaxAttempts, resolved.Attempts);
        Assert.Contains("Removed 1 expired push subscription(s)", app.Logs.All);
    }

    [Fact]
    public async Task Channel_secrets_never_appear_in_logs_pages_or_the_database_in_plain_text()
    {
        await using var tg = await FakeTelegram.CreateAsync();
        await using var slack = await FakeSlack.CreateAsync();
        await using var push = await FakePush.CreateAsync();
        await using var app = new TestApp(await pg.CreateDatabaseAsync(), settings: new Dictionary<string, string?>
        {
            ["Channels:TelegramApiBaseUrl"] = tg.BaseUrl, ["Channels:SlackApiBaseUrl"] = slack.ApiUrl,
        });
        var project = await Kit.ProjectAsync(app);
        await Kit.UserAsync(app, "admin", admin: true);
        var client = await Kit.SignInAsync(app, "admin");

        // Connect both chat channels through the settings page, as an administrator would.
        var page = await client.GetStringAsync("/settings/notifications");
        Assert.Equal(HttpStatusCode.Redirect, (await client.PostAsync("/settings/notifications?handler=Telegram", new FormUrlEncodedContent(new Dictionary<string, string>
            { ["botToken"] = FakeTelegram.Token, ["__RequestVerificationToken"] = Kit.Token(page) }))).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await client.PostAsync("/settings/notifications?handler=Slack", new FormUrlEncodedContent(new Dictionary<string, string>
            { ["botToken"] = FakeSlack.BotToken, ["appToken"] = FakeSlack.AppToken, ["__RequestVerificationToken"] = Kit.Token(page) }))).StatusCode);
        page = await client.GetStringAsync("/settings/notifications");
        Assert.Contains("Connected as @pm_test_bot", page);
        Assert.Contains("Connected to Test Team", page);

        // Failures with tokens in flight: Telegram down (token in the URL path), push endpoint failing.
        await Kit.RouteAsync(app, project.Id, Channels.Telegram, "-100200");
        await Kit.RouteAsync(app, project.Id, Channels.Slack, "C0ALERTS");
        tg.Mode = FakeMode.Down;
        await Kit.OpenIncidentAsync(app, project);
        await app.Worker.DeliverOutboxAsync(Kit.Ct);
        Assert.Contains("Delivery via telegram failed", app.Logs.All);
        Assert.Single(slack.Messages);                                          // Slack unaffected

        string vapidPrivate;
        await using (var scope = app.Scope())
            vapidPrivate = (await scope.ServiceProvider.GetRequiredService<ChannelConfig>().SecretsAsync<WebPushSecrets>(Channels.WebPush, Kit.Ct))!.PrivateKey;
        var stored = await app.WithDbAsync(db => db.Set<ChannelSettings>().AsNoTracking().ToListAsync());
        var storedText = string.Join('\n', stored.Select(s => $"{s.ProtectedSecrets} {s.PublicInfo} {s.LastError}"));
        var html = page + await client.GetStringAsync($"/p/{project.Slug}/integrations") + await client.GetStringAsync("/inbox");
        var audit = string.Join('\n', (await app.WithDbAsync(db => db.Audit.AsNoTracking().ToListAsync())).Select(a => a.Detail));

        foreach (var secret in new[] { FakeTelegram.Token, FakeSlack.BotToken, FakeSlack.AppToken, vapidPrivate, "AAF-TEST-telegram", "TESTslack" })
        {
            Assert.DoesNotContain(secret, app.Logs.All);
            Assert.DoesNotContain(secret, storedText);
            Assert.DoesNotContain(secret, html);
            Assert.DoesNotContain(secret, audit);
        }
        Assert.Contains("channel.configure", (await Kit.AuditAsync(app, "channel.configure")).Select(a => a.Action));
    }
}
