using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using ProjectMonitor.Core.Data;

namespace ProjectMonitor.Core.Notifications.Chat;

/// <summary>Minimal Slack Web API client (bot token for messages, app-level token for Socket Mode).</summary>
public sealed class SlackApi(HttpClient http, string baseUrl, SlackSecrets secrets, TimeSpan timeout)
{
    public const string HttpClientName = "slack";

    public Task<JsonElement> BotAsync(string method, object payload, CancellationToken ct) => CallAsync(method, payload, secrets.BotToken, ct);
    public Task<JsonElement> AppAsync(string method, CancellationToken ct) => CallAsync(method, new { }, secrets.AppToken, ct);

    private async Task<JsonElement> CallAsync(string method, object payload, string token, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl.TrimEnd('/')}/{method}") { Content = JsonContent.Create(payload) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        HttpResponseMessage response;
        try { response = await http.SendAsync(request, cts.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException($"Slack {method} timed out"); }
        using (response)
        {
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                throw new ChannelRateLimitedException(response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(30));
            JsonElement body;
            try { body = await response.Content.ReadFromJsonAsync<JsonElement>(cts.Token); }
            catch (JsonException) { throw new HttpRequestException($"Slack {method} returned HTTP {(int)response.StatusCode}"); }
            if (body.TryGetProperty("ok", out var ok) && ok.GetBoolean()) return body;

            var error = body.TryGetProperty("error", out var e) ? e.GetString() ?? "unknown" : $"http_{(int)response.StatusCode}";
            throw error switch
            {
                "ratelimited" => new ChannelRateLimitedException(TimeSpan.FromSeconds(30)),
                "message_not_found" or "cant_update_message" => new ChatMessageGoneException(),
                "channel_not_found" or "not_in_channel" or "is_archived" or "msg_too_long" or "invalid_blocks"
                    => new DeliveryAbandonedException($"Slack: {error}"),
                _ => new HttpRequestException($"Slack {method} failed: {error}"),
            };
        }
    }

    public static string Escape(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    public static object[] Blocks(IncidentChatView view)
    {
        var text = new StringBuilder()
            .Append('*').Append(view.StateEmoji).Append(' ').Append(Escape(view.Code)).Append(" · ").Append(Escape(view.StateLine)).Append("*\n")
            .Append(Escape(view.Title)).Append('\n')
            .Append(Escape(view.ProjectName)).Append(view.Detail is null ? "" : " · " + Escape(view.Detail));
        if (view.ActivityLine is not null) text.Append('\n').Append(Escape(view.ActivityLine));
        text.Append("\n<").Append(view.Link).Append("|Open in Project Monitor>");

        var blocks = new List<object> { new { type = "section", text = new { type = "mrkdwn", text = text.ToString() } } };
        var buttons = new List<object>();
        if (view.ShowAcknowledge)
            buttons.Add(new { type = "button", action_id = "pm_ack", style = "primary", value = view.IncidentId.ToString("N"), text = new { type = "plain_text", text = "Acknowledge" } });
        if (view.ShowMute)
            buttons.Add(new { type = "button", action_id = "pm_mute", value = view.IncidentId.ToString("N"), text = new { type = "plain_text", text = "Mute 1h" } });
        if (buttons.Count > 0) blocks.Add(new { type = "actions", elements = buttons });
        return blocks.ToArray();
    }
}

public sealed class SlackConnector(ChannelConfig config, IHttpClientFactory http, IOptions<ChannelOptions> options)
{
    public async Task<SlackApi?> CreateAsync(CancellationToken ct)
    {
        var secrets = await config.SecretsAsync<SlackSecrets>(Channels.Slack, ct);
        return secrets is null ? null : Create(secrets);
    }

    public SlackApi Create(SlackSecrets secrets) =>
        new(http.CreateClient(SlackApi.HttpClientName), options.Value.SlackApiBaseUrl, secrets, options.Value.RequestTimeout);
}

public sealed class SlackChannel(AppDbContext db, SlackConnector connector, IOptions<AppOptions> app, TimeProvider clock)
    : ChatChannelBase(db, app, clock)
{
    public override string Name => Channels.Slack;

    private async Task<SlackApi> ApiAsync(CancellationToken ct)
        => await connector.CreateAsync(ct) ?? throw new DeliveryAbandonedException("Slack is not configured");

    protected override async Task<string> PostAsync(string destination, IncidentChatView? view, string text, string? replyTo, CancellationToken ct)
    {
        var api = await ApiAsync(ct);
        var result = await api.BotAsync("chat.postMessage", new
        {
            channel = destination,
            text,
            blocks = view is null ? null : SlackApi.Blocks(view),
            thread_ts = replyTo,
            unfurl_links = false,
        }, ct);
        return result.GetProperty("ts").GetString()!;
    }

    protected override async Task<bool> EditAsync(string destination, string messageId, IncidentChatView view, CancellationToken ct)
    {
        var api = await ApiAsync(ct);
        try
        {
            await api.BotAsync("chat.update", new { channel = destination, ts = messageId, text = view.PlainText(), blocks = SlackApi.Blocks(view) }, ct);
            return true;
        }
        catch (ChatMessageGoneException) { return false; }
    }
}

/// <summary>
/// Slack Socket Mode: the app opens an outbound WebSocket (apps.connections.open) and receives button presses
/// and slash commands over it, so no public request URL is needed. Every envelope is acknowledged.
/// </summary>
public sealed class SlackListener(IServiceScopeFactory scopes, IOptions<ChannelOptions> options, ILogger<SlackListener> log) : BackgroundService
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
                var connected = await RunConnectionAsync(stop);
                if (!connected) { await Task.Delay(TimeSpan.FromSeconds(15), stop); continue; }
                failures = 0;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                failures++;
                log.LogWarning("Slack Socket Mode connection failed ({Error}); reconnecting", ex.GetType().Name);
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<ChannelConfig>().RecordStatusAsync(Channels.Slack, ex.GetType().Name, CancellationToken.None);
                }
                catch { /* informational */ }
                var wait = ex is ChannelRateLimitedException rl ? rl.RetryAfter : TimeSpan.FromSeconds(Math.Min(5 * Math.Pow(2, failures - 1), 300));
                await Task.Delay(wait, stop).ContinueWith(_ => { });
            }
        }
    }

    /// <summary>Opens one Socket Mode connection and serves it until Slack asks to reconnect. False when Slack is not configured.</summary>
    internal async Task<bool> RunConnectionAsync(CancellationToken ct)
    {
        string url;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var api = await scope.ServiceProvider.GetRequiredService<SlackConnector>().CreateAsync(ct);
            if (api is null) return false;
            url = (await api.AppAsync("apps.connections.open", ct)).GetProperty("url").GetString()!;
        }

        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri(url), ct);
        await using (var scope = scopes.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<ChannelConfig>().RecordStatusAsync(Channels.Slack, null, ct);

        var buffer = new byte[64 * 1024];
        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            using var message = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await ws.ReceiveAsync(buffer, ct);
                if (result.MessageType == WebSocketMessageType.Close) return true;
                message.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage);

            using var doc = JsonDocument.Parse(message.ToArray());
            var envelope = doc.RootElement;
            var type = envelope.TryGetProperty("type", out var t) ? t.GetString() : null;
            if (type == "disconnect")
            {
                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "reconnect", ct);
                return true;
            }
            if (!envelope.TryGetProperty("envelope_id", out var idEl)) continue;

            object? ackPayload = null;
            try
            {
                ackPayload = await HandleAsync(type, envelope.GetProperty("payload"), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning("Failed to handle a Slack {Type} event: {Error}", type, ex.GetType().Name);
            }
            var ack = JsonSerializer.SerializeToUtf8Bytes(new { envelope_id = idEl.GetString(), payload = ackPayload });
            await ws.SendAsync(ack, WebSocketMessageType.Text, true, ct);
        }
        return true;
    }

    private async Task<object?> HandleAsync(string? type, JsonElement payload, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var actions = scope.ServiceProvider.GetRequiredService<ChatActions>();

        if (type == "interactive" && payload.TryGetProperty("type", out var pt) && pt.GetString() == "block_actions")
        {
            var userId = payload.GetProperty("user").GetProperty("id").GetString()!;
            var userName = payload.GetProperty("user").TryGetProperty("username", out var un) ? un.GetString() : null;
            foreach (var a in payload.GetProperty("actions").EnumerateArray())
            {
                var actionId = a.GetProperty("action_id").GetString();
                if (actionId is not ("pm_ack" or "pm_mute") || !Guid.TryParse(a.GetProperty("value").GetString(), out var incidentId)) continue;
                var reply = await actions.HandleAsync(new ChatCommand(Channels.Slack, userId, userName,
                    actionId == "pm_ack" ? ChatAction.Acknowledge : ChatAction.Mute, incidentId), ct);

                // Linked users who were refused get a private explanation; unlinked senders are ignored.
                if (reply is { Respond: true, Changed: false } && payload.TryGetProperty("channel", out var ch))
                {
                    var api = await scope.ServiceProvider.GetRequiredService<SlackConnector>().CreateAsync(ct);
                    if (api is not null)
                        await api.BotAsync("chat.postEphemeral", new { channel = ch.GetProperty("id").GetString(), user = userId, text = reply.Text }, ct);
                }
            }
            return null;
        }

        if (type == "slash_commands")
        {
            var command = payload.GetProperty("command").GetString();
            if (command != "/status") return null;
            var reply = await actions.HandleAsync(new ChatCommand(Channels.Slack, payload.GetProperty("user_id").GetString()!,
                payload.TryGetProperty("user_name", out var n) ? n.GetString() : null, ChatAction.Status), ct);
            // The acknowledgement payload is the command's response, shown only to the person who ran it.
            return reply.Respond ? new { response_type = "ephemeral", text = reply.Text } : null;
        }
        return null;
    }
}
