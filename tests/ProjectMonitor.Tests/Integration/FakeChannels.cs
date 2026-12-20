using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using ProjectMonitor.Core.Notifications.WebPush;

namespace ProjectMonitor.Tests.Integration;

/// <summary>Shared Kestrel plumbing for the fake external services (127.0.0.1, ephemeral port, no logging).</summary>
public abstract class FakeServer : IAsyncDisposable
{
    private WebApplication? _app;
    public string BaseUrl { get; private set; } = "";

    protected async Task StartAsync(Action<WebApplication> map)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        _app = builder.Build();
        _app.UseWebSockets();
        map(_app);
        await _app.StartAsync();
        BaseUrl = _app.Urls.First().TrimEnd('/');
    }

    protected static async Task<JsonElement> BodyAsync(HttpContext ctx)
    {
        using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
        return doc.RootElement.Clone();
    }

    protected static Task Json(HttpContext ctx, object body, int status = 200)
    {
        ctx.Response.StatusCode = status;
        return ctx.Response.WriteAsJsonAsync(body);
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null) await _app.DisposeAsync();
    }
}

public enum FakeMode { Ok, Down, RateLimited }

/// <summary>Telegram Bot API stand-in: records calls, keeps sent messages, serves queued updates by offset.</summary>
public sealed class FakeTelegram : FakeServer
{
    public const string Token = "7000000001:AAF-TEST-telegram-secret-ZZ9";
    public ConcurrentQueue<(string Method, JsonElement Body)> Calls { get; } = new();
    public ConcurrentDictionary<long, (string ChatId, string Text, JsonElement Markup)> Messages { get; } = new();
    public FakeMode Mode { get; set; } = FakeMode.Ok;
    private readonly List<JsonObject> _updates = [];
    private long _nextMessage = 100, _nextUpdate = 500;

    public static async Task<FakeTelegram> CreateAsync()
    {
        var fake = new FakeTelegram();
        await fake.StartAsync(app => app.MapPost("/bot{token}/{method}", fake.HandleAsync));
        return fake;
    }

    public IEnumerable<JsonElement> CallsTo(string method) => Calls.Where(c => c.Method == method).Select(c => c.Body);

    private async Task HandleAsync(HttpContext ctx)
    {
        var method = (string)ctx.GetRouteValue("method")!;
        var body = await BodyAsync(ctx);
        if (Mode == FakeMode.Down) { ctx.Response.StatusCode = 502; await ctx.Response.WriteAsync("<html>Bad Gateway</html>"); return; }
        if ((string)ctx.GetRouteValue("token")! != Token) { await Json(ctx, new { ok = false, error_code = 401, description = "Unauthorized" }, 401); return; }
        if (Mode == FakeMode.RateLimited)
        {
            await Json(ctx, new { ok = false, error_code = 429, description = "Too Many Requests: retry after 7", parameters = new { retry_after = 7 } }, 429);
            return;
        }
        Calls.Enqueue((method, body));

        switch (method)
        {
            case "getMe":
                await Json(ctx, new { ok = true, result = new { id = 7000000001, is_bot = true, username = "pm_test_bot" } });
                break;
            case "sendMessage":
            {
                var id = Interlocked.Increment(ref _nextMessage);
                Messages[id] = (Str(body.GetProperty("chat_id")), body.GetProperty("text").GetString()!, Markup(body));
                await Json(ctx, new { ok = true, result = new { message_id = id } });
                break;
            }
            case "editMessageText":
            {
                var id = body.GetProperty("message_id").GetInt64();
                if (!Messages.ContainsKey(id)) { await Json(ctx, new { ok = false, error_code = 400, description = "Bad Request: message to edit not found" }, 400); return; }
                Messages[id] = (Str(body.GetProperty("chat_id")), body.GetProperty("text").GetString()!, Markup(body));
                await Json(ctx, new { ok = true, result = true });
                break;
            }
            case "getUpdates":
            {
                var offset = body.TryGetProperty("offset", out var o) ? o.GetInt64() : 0;
                JsonArray result;
                lock (_updates) result = new JsonArray(_updates.Where(u => (long)u["update_id"]! >= offset).Select(u => (JsonNode)u.DeepClone()).ToArray());
                await Json(ctx, new JsonObject { ["ok"] = true, ["result"] = result });
                break;
            }
            default:
                await Json(ctx, new { ok = true, result = true });
                break;
        }
    }

    private static string Str(JsonElement e) => e.ValueKind == JsonValueKind.String ? e.GetString()! : e.GetRawText();
    private static JsonElement Markup(JsonElement body) => body.TryGetProperty("reply_markup", out var m) ? m.Clone() : default;

    private void Enqueue(JsonObject update)
    {
        lock (_updates)
        {
            update["update_id"] = Interlocked.Increment(ref _nextUpdate);
            _updates.Add(update);
        }
    }

    public void EnqueueButton(long fromUserId, string data, string username = "someone") => Enqueue(new JsonObject
    {
        ["callback_query"] = new JsonObject
        {
            ["id"] = Guid.NewGuid().ToString("N"),
            ["from"] = new JsonObject { ["id"] = fromUserId, ["is_bot"] = false, ["first_name"] = username, ["username"] = username },
            ["data"] = data,
        },
    });

    public void EnqueueText(long fromUserId, long chatId, string chatType, string text) => Enqueue(new JsonObject
    {
        ["message"] = new JsonObject
        {
            ["message_id"] = Interlocked.Increment(ref _nextMessage),
            ["from"] = new JsonObject { ["id"] = fromUserId, ["is_bot"] = false, ["first_name"] = "user" },
            ["chat"] = new JsonObject { ["id"] = chatId, ["type"] = chatType },
            ["text"] = text,
        },
    });

    /// <summary>The ids of the inline buttons on a message.</summary>
    public static List<string> Buttons(JsonElement markup) =>
        markup.ValueKind != JsonValueKind.Object ? [] :
        markup.GetProperty("inline_keyboard").EnumerateArray().SelectMany(r => r.EnumerateArray())
            .Select(b => b.GetProperty("callback_data").GetString()!).ToList();
}

/// <summary>Slack Web API and Socket Mode stand-in.</summary>
public sealed class FakeSlack : FakeServer
{
    public const string BotToken = "xoxb-1111-2222-TESTslackBOTsecret";
    public const string AppToken = "xapp-1-A111-3333-TESTslackAPPsecret";
    public ConcurrentQueue<(string Method, JsonElement Body)> Calls { get; } = new();
    public ConcurrentDictionary<string, (string Channel, string Text, JsonElement Blocks)> Messages { get; } = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _acks = new();
    private WebSocket? _socket;
    private TaskCompletionSource _connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _ts = 1700000000;

    public static async Task<FakeSlack> CreateAsync()
    {
        var fake = new FakeSlack();
        await fake.StartAsync(app =>
        {
            app.MapPost("/api/{method}", fake.HandleAsync);
            app.Map("/socket", fake.SocketAsync);
        });
        return fake;
    }

    public string ApiUrl => BaseUrl + "/api";
    public IEnumerable<JsonElement> CallsTo(string method) => Calls.Where(c => c.Method == method).Select(c => c.Body);

    private async Task HandleAsync(HttpContext ctx)
    {
        var method = (string)ctx.GetRouteValue("method")!;
        var auth = ctx.Request.Headers.Authorization.ToString();
        var body = await BodyAsync(ctx);
        var expected = method == "apps.connections.open" ? AppToken : BotToken;
        if (auth != "Bearer " + expected) { await Json(ctx, new { ok = false, error = "invalid_auth" }); return; }
        Calls.Enqueue((method, body));

        switch (method)
        {
            case "auth.test": await Json(ctx, new { ok = true, team = "Test Team", user_id = "UBOT" }); break;
            case "apps.connections.open": await Json(ctx, new { ok = true, url = BaseUrl.Replace("http://", "ws://") + "/socket" }); break;
            case "chat.postMessage":
            {
                var ts = $"{Interlocked.Increment(ref _ts)}.000100";
                Messages[ts] = (body.GetProperty("channel").GetString()!, body.GetProperty("text").GetString()!, Blocks(body));
                await Json(ctx, new { ok = true, channel = body.GetProperty("channel").GetString(), ts });
                break;
            }
            case "chat.update":
            {
                var ts = body.GetProperty("ts").GetString()!;
                if (!Messages.ContainsKey(ts)) { await Json(ctx, new { ok = false, error = "message_not_found" }); return; }
                Messages[ts] = (body.GetProperty("channel").GetString()!, body.GetProperty("text").GetString()!, Blocks(body));
                await Json(ctx, new { ok = true, ts });
                break;
            }
            default: await Json(ctx, new { ok = true }); break;
        }
    }

    private static JsonElement Blocks(JsonElement body) => body.TryGetProperty("blocks", out var b) ? b.Clone() : default;

    public static List<string> ButtonActions(JsonElement blocks) =>
        blocks.ValueKind != JsonValueKind.Array ? [] :
        blocks.EnumerateArray().Where(b => b.GetProperty("type").GetString() == "actions")
            .SelectMany(b => b.GetProperty("elements").EnumerateArray()).Select(e => e.GetProperty("action_id").GetString()!).ToList();

    private async Task SocketAsync(HttpContext ctx)
    {
        if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
        using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
        _socket = ws;
        await SendAsync(new { type = "hello", num_connections = 1 });
        _connected.TrySetResult();
        var buffer = new byte[64 * 1024];
        try
        {
            while (ws.State == WebSocketState.Open)
            {
                var result = await ws.ReceiveAsync(buffer, CancellationToken.None);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                    break;
                }
                using var doc = JsonDocument.Parse(buffer.AsMemory(0, result.Count));
                var ack = doc.RootElement.Clone();
                _acks.GetOrAdd(ack.GetProperty("envelope_id").GetString()!, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult(ack);
            }
        }
        catch (WebSocketException) { /* client went away */ }
        finally
        {
            _socket = null;
            _connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    public Task Connected => _connected.Task.WaitAsync(TimeSpan.FromSeconds(10));

    private Task SendAsync(object message) =>
        _socket!.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message), WebSocketMessageType.Text, true, CancellationToken.None);

    /// <summary>Sends an envelope and waits for the app's acknowledgement (its payload, if any).</summary>
    public async Task<JsonElement> SendEnvelopeAsync(string type, object payload)
    {
        var id = Guid.NewGuid().ToString();
        var waiter = _acks.GetOrAdd(id, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
        await SendAsync(new { envelope_id = id, type, payload, accepts_response_payload = type == "slash_commands" });
        return await waiter.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    public Task DisconnectAsync() => SendAsync(new { type = "disconnect", reason = "refresh_requested" });

    public static object Button(string userId, string actionId, Guid incidentId, string channel = "C0ALERTS") => new
    {
        type = "block_actions",
        user = new { id = userId, username = userId.ToLowerInvariant() },
        channel = new { id = channel },
        actions = new[] { new { action_id = actionId, value = incidentId.ToString("N"), type = "button" } },
    };

    public static object Slash(string userId, string command) => new { command, text = "", user_id = userId, user_name = userId.ToLowerInvariant(), channel_id = "C0ALERTS" };
}

/// <summary>A push service that records requests and answers with a configurable status per subscription.</summary>
public sealed class FakePush : FakeServer
{
    public ConcurrentQueue<(string Id, Dictionary<string, string> Headers, byte[] Body)> Requests { get; } = new();
    public ConcurrentDictionary<string, int> Status { get; } = new();

    public static async Task<FakePush> CreateAsync()
    {
        var fake = new FakePush();
        await fake.StartAsync(app => app.MapPost("/push/{id}", fake.HandleAsync));
        return fake;
    }

    public string Endpoint(string id) => $"{BaseUrl}/push/{id}";

    private async Task HandleAsync(HttpContext ctx)
    {
        var id = (string)ctx.GetRouteValue("id")!;
        using var ms = new MemoryStream();
        await ctx.Request.Body.CopyToAsync(ms);
        var headers = ctx.Request.Headers.ToDictionary(h => h.Key.ToLowerInvariant(), h => h.Value.ToString());
        Requests.Enqueue((id, headers, ms.ToArray()));
        ctx.Response.StatusCode = Status.GetValueOrDefault(id, 201);
    }
}

/// <summary>A browser's push keys: what PushManager.subscribe() would create.</summary>
public sealed class TestDevice : IDisposable
{
    public ECDiffieHellman Key { get; } = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
    public byte[] Auth { get; } = RandomNumberGenerator.GetBytes(16);
    public string P256dh => Base64Url.EncodeToString(WebPushCrypto.Uncompressed(Key.ExportParameters(false).Q));
    public string AuthText => Base64Url.EncodeToString(Auth);
    public JsonElement Decrypt(byte[] body) => JsonDocument.Parse(WebPushCrypto.Decrypt(body, Key, Auth)).RootElement.Clone();
    public void Dispose() => Key.Dispose();
}

/// <summary>Collects every formatted log line (with exceptions) written by the app under test.</summary>
public sealed class LogCapture : ILoggerProvider
{
    public ConcurrentQueue<string> Lines { get; } = new();
    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);
    public void Dispose() { }
    public string All => string.Join('\n', Lines);

    private sealed class Logger(LogCapture owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var sb = new StringBuilder().Append(logLevel).Append(' ').Append(category).Append(": ").Append(formatter(state, exception));
            if (state is IEnumerable<KeyValuePair<string, object?>> props)
                foreach (var p in props) sb.Append(" |").Append(p.Key).Append('=').Append(p.Value);
            if (exception is not null) sb.Append('\n').Append(exception);
            owner.Lines.Enqueue(sb.ToString());
        }
    }
}
