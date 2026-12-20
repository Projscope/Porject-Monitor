using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ProjectMonitor.Core.Data;

namespace ProjectMonitor.Core.Notifications.Chat;

/// <summary>Minimal Telegram Bot API client. The token is part of the URL path, so this client's HTTP logging is removed.</summary>
public sealed class TelegramApi(HttpClient http, string baseUrl, string token, TimeSpan timeout)
{
    public const string HttpClientName = "telegram";

    public async Task<JsonElement> CallAsync(string method, object payload, CancellationToken ct, TimeSpan? requestTimeout = null)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(requestTimeout ?? timeout);
        HttpResponseMessage response;
        try
        {
            response = await http.PostAsJsonAsync($"{baseUrl.TrimEnd('/')}/bot{token}/{method}", payload, cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Telegram {method} timed out");
        }
        using (response)
        {
            JsonElement body;
            try { body = await response.Content.ReadFromJsonAsync<JsonElement>(cts.Token); }
            catch (JsonException) { throw new HttpRequestException($"Telegram {method} returned HTTP {(int)response.StatusCode}"); }

            if (body.TryGetProperty("ok", out var ok) && ok.GetBoolean())
                return body.GetProperty("result");

            var description = body.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "";
            var code = body.TryGetProperty("error_code", out var c) ? c.GetInt32() : (int)response.StatusCode;
            if (code == 429)
            {
                var retry = body.TryGetProperty("parameters", out var p) && p.TryGetProperty("retry_after", out var r) ? r.GetInt32() : 30;
                throw new ChannelRateLimitedException(TimeSpan.FromSeconds(retry));
            }
            if (description.Contains("message is not modified", StringComparison.OrdinalIgnoreCase)) return default;
            if (description.Contains("message to edit not found", StringComparison.OrdinalIgnoreCase)) throw new ChatMessageGoneException();
            if (code is 400 or 403 && (description.Contains("chat not found", StringComparison.OrdinalIgnoreCase)
                                        || description.Contains("blocked", StringComparison.OrdinalIgnoreCase)
                                        || description.Contains("not a member", StringComparison.OrdinalIgnoreCase)
                                        || description.Contains("kicked", StringComparison.OrdinalIgnoreCase)))
                throw new DeliveryAbandonedException($"Telegram: {description}");
            throw new HttpRequestException($"Telegram {method} failed: {code} {description}");
        }
    }

    public static object Keyboard(IncidentChatView? view)
    {
        var row = new List<object>();
        if (view?.ShowAcknowledge == true) row.Add(new { text = "Acknowledge", callback_data = $"ack:{view.IncidentId:N}" });
        if (view?.ShowMute == true) row.Add(new { text = "Mute 1h", callback_data = $"mute:{view.IncidentId:N}" });
        return new { inline_keyboard = row.Count == 0 ? Array.Empty<object[]>() : new[] { row.ToArray() } };
    }
}

public sealed class ChatMessageGoneException() : Exception("The chat message no longer exists");

/// <summary>Creates API clients from the stored (encrypted) channel secrets.</summary>
public sealed class TelegramConnector(ChannelConfig config, IHttpClientFactory http, IOptions<ChannelOptions> options)
{
    public async Task<TelegramApi?> CreateAsync(CancellationToken ct)
    {
        var secrets = await config.SecretsAsync<TelegramSecrets>(Channels.Telegram, ct);
        return secrets is null ? null : Create(secrets.BotToken);
    }

    public TelegramApi Create(string token) =>
        new(http.CreateClient(TelegramApi.HttpClientName), options.Value.TelegramApiBaseUrl, token, options.Value.RequestTimeout);
}

public sealed class TelegramChannel(AppDbContext db, TelegramConnector connector, IOptions<AppOptions> app, TimeProvider clock)
    : ChatChannelBase(db, app, clock)
{
    public override string Name => Channels.Telegram;

    private async Task<TelegramApi> ApiAsync(CancellationToken ct)
        => await connector.CreateAsync(ct) ?? throw new DeliveryAbandonedException("Telegram is not configured");

    protected override async Task<string> PostAsync(string destination, IncidentChatView? view, string text, string? replyTo, CancellationToken ct)
    {
        var api = await ApiAsync(ct);
        var payload = new JsonObject
        {
            ["chat_id"] = destination,
            ["text"] = text,
            ["link_preview_options"] = new JsonObject { ["is_disabled"] = true },
        };
        if (view is not null) payload["reply_markup"] = JsonSerializer.SerializeToNode(TelegramApi.Keyboard(view));
        if (replyTo is not null) payload["reply_parameters"] = new JsonObject { ["message_id"] = long.Parse(replyTo), ["allow_sending_without_reply"] = true };
        var result = await api.CallAsync("sendMessage", payload, ct);
        return result.GetProperty("message_id").GetInt64().ToString();
    }

    protected override async Task<bool> EditAsync(string destination, string messageId, IncidentChatView view, CancellationToken ct)
    {
        var api = await ApiAsync(ct);
        try
        {
            await api.CallAsync("editMessageText", new
            {
                chat_id = destination,
                message_id = long.Parse(messageId),
                text = view.PlainText(),
                link_preview_options = new { is_disabled = true },
                reply_markup = TelegramApi.Keyboard(view),
            }, ct);
            return true;
        }
        catch (ChatMessageGoneException) { return false; }
    }
}

/// <summary>
/// Receives button presses and commands by long polling getUpdates: outbound connections only, no webhook or
/// public URL. The last processed update id is stored, so a restart neither loses nor repeats actions.
/// </summary>
public sealed class TelegramListener(IServiceScopeFactory scopes, IOptions<ChannelOptions> options, ILogger<TelegramListener> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (!options.Value.ListenersEnabled) return;
        await Task.Yield();
        var failures = 0;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var handled = await PollOnceAsync(stop);
                failures = 0;
                if (handled < 0) await Task.Delay(TimeSpan.FromSeconds(15), stop);   // not configured
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                failures++;
                log.LogWarning("Telegram polling failed ({Error}); retrying", ex.GetType().Name);
                await RecordAsync(ex is ChannelRateLimitedException ? "rate limited" : ex.GetType().Name);
                var wait = ex is ChannelRateLimitedException rl ? rl.RetryAfter : TimeSpan.FromSeconds(Math.Min(5 * Math.Pow(2, failures - 1), 300));
                await Task.Delay(wait, stop).ContinueWith(_ => { });
            }
        }
    }

    private async Task RecordAsync(string error)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ChannelConfig>().RecordStatusAsync(Channels.Telegram, error, CancellationToken.None);
        }
        catch { /* status is informational */ }
    }

    /// <summary>One getUpdates round. Returns the number of updates handled, or -1 when Telegram is not configured.</summary>
    internal async Task<int> PollOnceAsync(CancellationToken ct, int? timeoutSeconds = null)
    {
        await using var scope = scopes.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var api = await sp.GetRequiredService<TelegramConnector>().CreateAsync(ct);
        if (api is null) return -1;
        var config = sp.GetRequiredService<ChannelConfig>();
        var db = sp.GetRequiredService<AppDbContext>();
        var settings = (await config.GetAsync(Channels.Telegram, ct))!;
        var poll = timeoutSeconds ?? options.Value.TelegramPollTimeoutSeconds;

        var updates = await api.CallAsync("getUpdates", new
        {
            offset = (settings.Cursor ?? 0) + 1,
            timeout = poll,
            allowed_updates = new[] { "message", "callback_query" },
        }, ct, TimeSpan.FromSeconds(poll + 15));
        await config.RecordStatusAsync(Channels.Telegram, null, ct);

        var handled = 0;
        foreach (var update in updates.EnumerateArray())
        {
            var updateId = update.GetProperty("update_id").GetInt64();
            try
            {
                await HandleAsync(api, sp.GetRequiredService<ChatActions>(), update, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One bad update must not block the rest; it is skipped after logging.
                log.LogWarning("Skipped Telegram update {UpdateId}: {Error}", updateId, ex.GetType().Name);
            }
            await db.Set<ChannelSettings>().Where(c => c.Channel == Channels.Telegram)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.Cursor, updateId), ct);
            handled++;
        }
        return handled;
    }

    private static async Task HandleAsync(TelegramApi api, ChatActions actions, JsonElement update, CancellationToken ct)
    {
        if (update.TryGetProperty("callback_query", out var cb))
        {
            var from = cb.GetProperty("from");
            var data = cb.TryGetProperty("data", out var d) ? d.GetString() ?? "" : "";
            var parts = data.Split(':', 2);
            ChatReply reply;
            if (parts.Length == 2 && Guid.TryParse(parts[1], out var incidentId) && parts[0] is "ack" or "mute")
                reply = await actions.HandleAsync(new ChatCommand(Channels.Telegram, from.GetProperty("id").GetInt64().ToString(), DisplayName(from),
                    parts[0] == "ack" ? ChatAction.Acknowledge : ChatAction.Mute, incidentId), ct);
            else
                reply = new ChatReply(false, "Unknown action.");
            // Every button press is answered (or the client keeps spinning), but senders who are not linked get no text.
            var answer = new JsonObject { ["callback_query_id"] = cb.GetProperty("id").GetString() };
            if (reply.Respond) answer["text"] = reply.Text;
            await api.CallAsync("answerCallbackQuery", answer, ct);
            return;
        }

        if (!update.TryGetProperty("message", out var msg) || !msg.TryGetProperty("text", out var textEl) || !msg.TryGetProperty("from", out var sender))
            return;
        var text = textEl.GetString() ?? "";
        var command = text.Split(' ', 2)[0].Split('@')[0].ToLowerInvariant();
        if (command is not ("/status" or "/start" or "/help")) return;

        var chat = msg.GetProperty("chat");
        var isPrivate = chat.GetProperty("type").GetString() == "private";
        var result = await actions.HandleAsync(new ChatCommand(Channels.Telegram, sender.GetProperty("id").GetInt64().ToString(), DisplayName(sender),
            command == "/status" ? ChatAction.Status : ChatAction.Help, IsPrivateChat: isPrivate), ct);
        if (result.Respond)
            await api.CallAsync("sendMessage", new
            {
                chat_id = chat.GetProperty("id").GetInt64(),
                text = result.Text,
                link_preview_options = new { is_disabled = true },
            }, ct);
    }

    private static string DisplayName(JsonElement user)
    {
        var name = user.TryGetProperty("username", out var u) ? "@" + u.GetString()
                 : user.TryGetProperty("first_name", out var f) ? f.GetString() : null;
        return name ?? "";
    }
}
