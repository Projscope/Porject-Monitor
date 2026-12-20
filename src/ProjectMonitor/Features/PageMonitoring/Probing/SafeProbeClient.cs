using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.RateLimiting;
using ProjectMonitor.Core.Projects;
using ProjectMonitor.Features.PageMonitoring.Discovery;
using ProjectMonitor.Features.PageMonitoring.Domain;

namespace ProjectMonitor.Features.PageMonitoring.Probing;

public sealed record ProbeRequest(string Url, Project Project, bool ReadBody);

public sealed record ProbeResult(
    CheckOutcome Outcome,
    int? StatusCode,
    string? FinalUrl,
    int? TtfbMs,
    int? TotalMs,
    string? Body,
    string? ContentType,
    string? Error);

/// <summary>
/// Outbound HTTP for probes and discovery. Only approved hosts are contacted; every resolved address and
/// every redirect hop is validated; private, loopback and link-local addresses are refused unless the
/// project explicitly allows them; requests are rate-limited per project; response bodies are bounded.
/// </summary>
public sealed class SafeProbeClient : IDisposable
{
    public const string UserAgent = "ProjectMonitor/1.0 (+self-hosted uptime and latency monitor)";
    private const int MaxRedirects = 5;
    private static readonly HttpRequestOptionsKey<bool> AllowPrivateKey = new("pm-allow-private");

    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<(Guid, int), RateLimiter> _limiters = new();
    public string ProbeId { get; }

    public SafeProbeClient(IConfiguration config)
    {
        ProbeId = config["Probe:Id"] ?? $"app@{Environment.MachineName}";
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(10),
            ConnectCallback = ConnectAsync,
        };
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
    }

    public static IReadOnlySet<string> ApprovedHosts(Project p)
    {
        var set = new HashSet<string>(p.ApprovedHosts.Select(h => h.Trim().ToLowerInvariant()).Where(h => h.Length > 0));
        set.Add(UrlNormalizer.HostOf(p.BaseUrl));
        return set;
    }

    public async Task<ProbeResult> ProbeAsync(ProbeRequest req, CancellationToken ct)
    {
        var project = req.Project;
        var approved = ApprovedHosts(project);
        var limiter = _limiters.GetOrAdd((project.Id, project.Schedule.MaxRequestsPerMinute), k => CreateLimiter(k.Item2));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, project.Schedule.TimeoutSeconds)));

        var sw = Stopwatch.StartNew();
        var url = req.Url;
        try
        {
            for (var hop = 0; ; hop++)
            {
                var uri = new Uri(url);
                if (!approved.Contains(uri.IdnHost.ToLowerInvariant()))
                    return new(CheckOutcome.Blocked, null, url, null, (int)sw.ElapsedMilliseconds, null, null,
                        $"host {uri.IdnHost} is not approved for this project");

                using var lease = await limiter.AcquireAsync(1, timeout.Token);
                if (!lease.IsAcquired) throw new RateLimitRejectedException("project request-rate limit queue is full");
                using var msg = new HttpRequestMessage(HttpMethod.Get, uri);
                msg.Options.Set(AllowPrivateKey, project.AllowPrivateAddresses);
                msg.Headers.Accept.ParseAdd("text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");

                using var resp = await _http.SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                var ttfb = (int)sw.ElapsedMilliseconds;
                var status = (int)resp.StatusCode;

                if (status is >= 300 and < 400 && resp.Headers.Location is { } location)
                {
                    if (hop >= MaxRedirects)
                        return new(CheckOutcome.HttpError, status, url, ttfb, (int)sw.ElapsedMilliseconds, null, null, "too many redirects");
                    url = new Uri(uri, location).AbsoluteUri;
                    continue;
                }

                string? body = null;
                if (req.ReadBody || status < 400)
                    body = await ReadBoundedAsync(resp, project.Crawl.MaxResponseBytes, req.ReadBody, timeout.Token);
                var total = (int)sw.ElapsedMilliseconds;
                var contentType = resp.Content.Headers.ContentType?.MediaType;
                var finalUrl = UrlNormalizer.Normalize(url) == UrlNormalizer.Normalize(req.Url) ? null : url;
                var outcome = status is >= 200 and < 400 ? CheckOutcome.Success : CheckOutcome.HttpError;
                return new(outcome, status, finalUrl, ttfb, total, body, contentType, outcome == CheckOutcome.Success ? null : $"HTTP {status}");
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new(CheckOutcome.Timeout, null, null, null, (int)sw.ElapsedMilliseconds, null, null,
                $"no complete response within {project.Schedule.TimeoutSeconds} s");
        }
        catch (HttpRequestException ex) when (ex.InnerException is BlockedAddressException blocked)
        {
            return new(CheckOutcome.Blocked, null, null, null, (int)sw.ElapsedMilliseconds, null, null, blocked.Message);
        }
        catch (RateLimitRejectedException ex)
        {
            return new(CheckOutcome.Blocked, null, null, null, (int)sw.ElapsedMilliseconds, null, null, ex.Message);
        }
        catch (HttpRequestException ex)
        {
            return new(CheckOutcome.NetworkError, null, null, null, (int)sw.ElapsedMilliseconds, null, null, Describe(ex));
        }
    }

    private static async Task<string?> ReadBoundedAsync(HttpResponseMessage resp, int maxBytes, bool keep, CancellationToken ct)
    {
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[16 * 1024];
        using var ms = keep ? new MemoryStream() : null;
        var read = 0;
        while (read < maxBytes)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, maxBytes - read)), ct);
            if (n == 0) break;
            read += n;
            ms?.Write(buffer, 0, n);
        }
        if (ms is null) return null;
        var charset = resp.Content.Headers.ContentType?.CharSet;
        Encoding enc;
        try { enc = charset is null ? Encoding.UTF8 : Encoding.GetEncoding(charset.Trim('"')); }
        catch (ArgumentException) { enc = Encoding.UTF8; }
        return enc.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static RateLimiter CreateLimiter(int perMinute)
    {
        perMinute = Math.Max(1, perMinute);
        return new TokenBucketRateLimiter(new TokenBucketRateLimiterOptions
        {
            TokenLimit = Math.Max(1, perMinute / 10),
            TokensPerPeriod = 1,
            ReplenishmentPeriod = TimeSpan.FromMilliseconds(60_000.0 / perMinute),
            QueueLimit = 10_000,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            AutoReplenishment = true,
        });
    }

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext ctx, CancellationToken ct)
    {
        var allowPrivate = ctx.InitialRequestMessage.Options.TryGetValue(AllowPrivateKey, out var a) && a;
        var addresses = IPAddress.TryParse(ctx.DnsEndPoint.Host, out var literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(ctx.DnsEndPoint.Host, ct);
        var allowed = addresses.Where(ip => allowPrivate || IsPublic(ip)).ToArray();
        if (allowed.Length == 0)
            throw new BlockedAddressException($"{ctx.DnsEndPoint.Host} resolves only to private or reserved addresses");

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(allowed, ctx.DnsEndPoint.Port, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public static bool IsPublic(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)) return false;
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return !(b[0] == 10
                     || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                     || (b[0] == 192 && b[1] == 168)
                     || (b[0] == 169 && b[1] == 254)
                     || (b[0] == 100 && b[1] >= 64 && b[1] <= 127)
                     || b[0] == 0 || b[0] >= 224);
        }
        return !(ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast || ip.IsIPv6UniqueLocal);
    }

    private static string Describe(HttpRequestException ex) => ex.InnerException switch
    {
        BlockedAddressException b => b.Message,
        SocketException s => $"network error: {s.SocketErrorCode}",
        _ => ex.HttpRequestError == HttpRequestError.Unknown ? "network error" : $"network error: {ex.HttpRequestError}",
    };

    public void Dispose()
    {
        _http.Dispose();
        foreach (var l in _limiters.Values) l.Dispose();
    }
}

public sealed class BlockedAddressException(string message) : Exception(message);
public sealed class RateLimitRejectedException(string message) : Exception(message);
