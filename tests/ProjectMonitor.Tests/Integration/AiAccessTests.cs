using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ProjectMonitor.Core.AiAccess;
using ProjectMonitor.Core.Data;
using ProjectMonitor.Core.Projects;
using ProjectMonitor.Core.Scheduling;
using ProjectMonitor.Features.PageMonitoring.Domain;
using ProjectMonitor.Features.PageMonitoring.Queries;

namespace ProjectMonitor.Tests.Integration;

internal static class AiKit
{
    public static async Task<string> IssueAsync(TestApp app, IEnumerable<Guid> projects, string[]? scopes = null, int days = 90)
    {
        await using var scope = app.Scope();
        var (_, plain, error) = await scope.ServiceProvider.GetRequiredService<AiTokenService>()
            .CreateAsync(new NewAiToken($"t-{Guid.NewGuid():N}"[..20], "tests", projects.ToList(), scopes ?? [AiScopes.Monitoring], days), "admin", Kit.Ct);
        Assert.Null(error);
        return plain!;
    }

    public static HttpClient Api(TestApp app, string? token)
    {
        var client = app.CreateClient();
        if (token is not null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    public static async Task<McpClient> McpAsync(TestApp app, string token) =>
        await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri("https://localhost/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + token },
        }, app.CreateClient(), null, ownsHttpClient: true));

    public static async Task<JsonNode> ToolJsonAsync(McpClient mcp, string tool, Dictionary<string, object?> args)
    {
        var result = await mcp.CallToolAsync(tool, args);
        Assert.True(result.IsError != true, string.Join(" ", result.Content.OfType<TextContentBlock>().Select(t => t.Text)));
        return JsonNode.Parse(JsonSerializer.Serialize(result.StructuredContent))!;
    }

    public static async Task<Project> OtherProjectAsync(TestApp app)
    {
        await using var scope = app.Scope();
        var (project, error) = await scope.ServiceProvider.GetRequiredService<ProjectService>().RegisterAsync(
            new RegisterProject("Other shop", "https://other.test/", "test", [], "UTC", AllowPrivateAddresses: true, 60), "tester", Kit.Ct);
        Assert.Null(error);
        return project!;
    }

    /// <summary>Pages /a (+100% p95), /b (+10%) and /c (new, no baseline) with scheduled samples in both 30-day periods.</summary>
    public static Task SeedLatencyAsync(TestApp app, Project project) => app.WithDbAsync(async db =>
    {
        var now = app.Clock.GetUtcNow();
        MonitoredPage Page(string path) => new() { ProjectId = project.Id, Url = "https://site.test" + path, FirstSeenAt = now.AddDays(-70), Origin = PageOrigin.Manual };
        var a = Page("/a"); var b = Page("/b"); var c = Page("/c");
        db.AddRange(a, b, c);
        void Samples(MonitoredPage p, int daysAgo, params int[] ms)
        {
            for (var i = 0; i < ms.Length; i++)
                db.Add(new PageObservation
                {
                    RunId = Guid.NewGuid(), PageId = p.Id, ProjectId = project.Id, At = now.AddDays(-daysAgo).AddMinutes(i),
                    Trigger = JobTrigger.Scheduled, Outcome = CheckOutcome.Success, StatusCode = 200, TotalMs = ms[i], TtfbMs = ms[i] / 2, ProbeId = "test",
                });
        }
        Samples(a, 40, 100, 100, 100, 100); Samples(a, 5, 200, 200, 200, 200);
        Samples(b, 40, 100, 100, 100, 100); Samples(b, 5, 110, 110, 110, 110);
        Samples(c, 5, 50, 50, 50, 50);
        return await db.SaveChangesAsync();
    });

    public static bool SameJson(JsonNode a, JsonNode b) => JsonNode.DeepEquals(a, b);
}

/// <summary>Slice 3: /api/v1 and /mcp give the same answers as the dashboard, within the token's projects and scopes.</summary>
[Collection("pg")]
public class AiAccessTests(PostgresServer pg)
{
    [Fact]
    public async Task Latency_comparison_ranks_regressions_and_api_mcp_and_dashboard_agree()
    {
        await using var app = new TestApp(await pg.CreateDatabaseAsync());
        var project = await Kit.ProjectAsync(app);
        await AiKit.SeedLatencyAsync(app, project);
        var token = await AiKit.IssueAsync(app, [project.Id]);
        using var api = AiKit.Api(app, token);

        var response = await api.GetAsync($"/api/v1/projects/{project.Slug}/pages/latency?days=30&sort=regression");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        var apiJson = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        var pages = apiJson["pages"]!.AsArray();
        Assert.Equal(["https://site.test/a", "https://site.test/b", "https://site.test/", "https://site.test/c"], pages.Select(p => (string)p!["url"]!));
        Assert.Equal(1.0, (double)pages[0]!["p95ChangePct"]!);
        Assert.Equal(200.0, (double)pages[0]!["current"]!["p95Ms"]!);
        Assert.Equal("ms", (string)apiJson["unit"]!);
        Assert.Equal(4, (int)apiJson["total"]!);
        Assert.False((bool)pages[3]!["comparable"]!);
        Assert.Contains("previous period", (string)pages[3]!["missingData"]!);
        Assert.Equal($"https://pm.test/p/{project.Slug}/pages/{pages[0]!["pageId"]}?days=30", (string)pages[0]!["dashboardUrl"]!);

        // The dashboard's query gives the same figures.
        await using (var scope = app.Scope())
        {
            var rows = await scope.ServiceProvider.GetRequiredService<PageStatsQuery>().PagesAsync(project.Id, 30, false, Kit.Ct);
            var a = rows.Single(r => r.Url.EndsWith("/a"));
            Assert.Equal(a.Current.P95Ms, (double)pages[0]!["current"]!["p95Ms"]!);
            Assert.Equal(a.Previous.MedianMs, (double)pages[0]!["previous"]!["medianMs"]!);
        }

        // Pagination is deterministic.
        var second = JsonNode.Parse(await api.GetStringAsync($"/api/v1/projects/{project.Slug}/pages/latency?days=30&limit=2&offset=2"))!;
        Assert.Equal(["https://site.test/", "https://site.test/c"], second["pages"]!.AsArray().Select(p => (string)p!["url"]!));
        Assert.Equal(JsonValueKind.Null, JsonSerializer.SerializeToElement(second["nextOffset"]).ValueKind);

        // MCP returns exactly the same structured result.
        await using var mcp = await AiKit.McpAsync(app, token);
        var tools = await mcp.ListToolsAsync();
        Assert.Equal(["compare_page_latency", "get_exposure_summary", "get_incident", "get_project_overview", "get_search_metrics", "list_incidents", "list_projects"],
            tools.Select(t => t.Name).Order());
        Assert.All(tools, t => Assert.True(t.ProtocolTool.Annotations?.ReadOnlyHint == true && t.ProtocolTool.Annotations.DestructiveHint == false));

        var mcpJson = await AiKit.ToolJsonAsync(mcp, "compare_page_latency", new() { ["project"] = project.Slug, ["days"] = 30, ["sort"] = "regression" });
        Assert.True(AiKit.SameJson(apiJson, mcpJson), $"API: {apiJson.ToJsonString()}\nMCP: {mcpJson.ToJsonString()}");

        var overviewApi = JsonNode.Parse(await api.GetStringAsync($"/api/v1/projects/{project.Id}/overview?days=30"))!;
        var overviewMcp = await AiKit.ToolJsonAsync(mcp, "get_project_overview", new() { ["project"] = project.Id.ToString(), ["days"] = 30 });
        Assert.True(AiKit.SameJson(overviewApi, overviewMcp));
        Assert.Equal(2, (int)overviewApi["latency"]!["comparablePages"]!);
        Assert.True((bool)overviewApi["latency"]!["hasBaseline"]!);

        // Each call is audited with the transport.
        var audit = await app.WithDbAsync(db => db.Audit.AsNoTracking().Where(a => a.Action.StartsWith("ai.")).ToListAsync());
        Assert.Contains(audit, a => a.Action == "ai.compare_page_latency" && a.Outcome == "ok" && a.Detail == "api" && a.ProjectId == project.Id);
        Assert.Contains(audit, a => a.Action == "ai.compare_page_latency" && a.Outcome == "ok" && a.Detail == "mcp");
    }

    [Fact]
    public async Task Tokens_see_only_their_projects_and_scopes()
    {
        await using var app = new TestApp(await pg.CreateDatabaseAsync());
        var mine = await Kit.ProjectAsync(app);
        var other = await AiKit.OtherProjectAsync(app);
        var token = await AiKit.IssueAsync(app, [mine.Id]);
        using var api = AiKit.Api(app, token);

        var list = JsonNode.Parse(await api.GetStringAsync("/api/v1/projects"))!;
        Assert.Equal([mine.Slug], list["projects"]!.AsArray().Select(p => (string)p!["slug"]!));

        // Another project looks exactly like a project that does not exist.
        foreach (var reference in new[] { other.Slug, other.Id.ToString(), "does-not-exist" })
        {
            var r = await api.GetAsync($"/api/v1/projects/{reference}/incidents");
            Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
            Assert.Equal("not_found", (string)JsonNode.Parse(await r.Content.ReadAsStringAsync())!["title"]!);
        }
        var noScope = await api.GetAsync($"/api/v1/projects/{mine.Slug}/search-metrics");
        Assert.Equal(HttpStatusCode.Forbidden, noScope.StatusCode);
        Assert.Contains("search:read", await noScope.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.BadRequest, (await api.GetAsync($"/api/v1/projects/{mine.Slug}/overview?days=45")).StatusCode);

        await using var mcp = await AiKit.McpAsync(app, token);
        var denied = await mcp.CallToolAsync("get_project_overview", new Dictionary<string, object?> { ["project"] = other.Slug });
        Assert.True(denied.IsError);
        Assert.StartsWith("not_found:", Assert.IsType<TextContentBlock>(Assert.Single(denied.Content)).Text);

        // With the scopes granted, search and exposure answer "not available" rather than pretending.
        var full = AiKit.Api(app, await AiKit.IssueAsync(app, [mine.Id], AiScopes.All));
        var search = JsonNode.Parse(await full.GetStringAsync($"/api/v1/projects/{mine.Slug}/search-metrics"))!;
        Assert.False((bool)search["available"]!);

        var audit = await app.WithDbAsync(db => db.Audit.AsNoTracking().Where(a => a.Action == "ai.list_incidents").ToListAsync());
        Assert.Equal(3, audit.Count(a => a.Outcome == "not_found" && a.ProjectId == null));
    }

    [Fact]
    public async Task Invalid_tokens_get_one_401_and_three_lock_the_source_with_escalation()
    {
        await using var app = new TestApp(await pg.CreateDatabaseAsync());
        var project = await Kit.ProjectAsync(app);
        var token = await AiKit.IssueAsync(app, [project.Id]);
        Assert.True(AiTokenFormat.TryParse(token, out var tokenId, out _));
        using var good = AiKit.Api(app, token);
        using var anonymous = AiKit.Api(app, null);

        // Requests without a token (MCP discovery probes) are refused but never count.
        for (var i = 0; i < 5; i++)
        {
            var r = await anonymous.GetAsync("/api/v1/projects");
            Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
            Assert.Equal("Bearer realm=\"project-monitor\"", r.Headers.WwwAuthenticate.ToString());
        }
        var mcpProbe = await anonymous.PostAsync("/mcp", new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, mcpProbe.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await good.GetAsync("/api/v1/projects")).StatusCode);

        // Three kinds of bad token, one identical answer each.
        var bodies = new List<string>();
        foreach (var bad in new[] { "not-a-token", "pm_zzzzzzzzzzzz_" + new string('A', 43), token[..^4] + "AAAA" })
        {
            var r = await AiKit.Api(app, bad).GetAsync("/api/v1/projects");
            Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
            bodies.Add(await r.Content.ReadAsStringAsync());
        }
        Assert.Single(bodies.Distinct());

        // The third failure locked the source: even the valid token gets 429 now, on both transports.
        var locked = await good.GetAsync("/api/v1/projects");
        Assert.Equal(HttpStatusCode.TooManyRequests, locked.StatusCode);
        Assert.Equal(TimeSpan.FromMinutes(5), locked.Headers.RetryAfter?.Delta);
        var lockedMcp = await AiKit.Api(app, token).PostAsync("/mcp", new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.TooManyRequests, lockedMcp.StatusCode);

        var reasons = await app.WithDbAsync(db => db.Audit.AsNoTracking().Where(a => a.Action == "ai.auth").OrderBy(a => a.Id).Select(a => a.Detail).ToListAsync());
        Assert.Equal(["malformed via api", "unknown-token via api", "wrong-secret via api"], reasons);
        Assert.Single(await Kit.AuditAsync(app, "ai.ip-lockout"));
        Assert.Contains(await Kit.OutboxAsync(app, "inbox"), o => o.Title == "AI access lockout");

        // After 5 minutes it works again; the next lockout lasts 10 minutes.
        app.Clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(HttpStatusCode.OK, (await good.GetAsync("/api/v1/projects")).StatusCode);
        for (var i = 0; i < 3; i++) await AiKit.Api(app, "pm_zzzzzzzzzzzz_" + new string('B', 43)).GetAsync("/api/v1/projects");
        Assert.Equal(TimeSpan.FromMinutes(10), (await good.GetAsync("/api/v1/projects")).Headers.RetryAfter?.Delta);

        var stored = await app.WithDbAsync(db => db.Set<AiToken>().AsNoTracking().SingleAsync(t => t.TokenId == tokenId));
        Assert.Equal("api", stored.LastUsedTransport);
        Assert.NotNull(stored.LastUsedAt);
    }

    [Fact]
    public async Task Rotated_revoked_and_expired_tokens_stop_working()
    {
        await using var app = new TestApp(await pg.CreateDatabaseAsync());
        var project = await Kit.ProjectAsync(app);
        var lockout = app.Services.GetRequiredService<AiLockout>();
        void Unlock() { foreach (var l in lockout.Inner.Locked()) lockout.Inner.Unlock(l.Category, l.Key); }

        var original = await AiKit.IssueAsync(app, [project.Id], days: 30);
        var row = await app.WithDbAsync(db => db.Set<AiToken>().AsNoTracking().SingleAsync());
        Assert.Equal(HttpStatusCode.OK, (await AiKit.Api(app, original).GetAsync("/api/v1/projects")).StatusCode);

        string rotated;
        await using (var scope = app.Scope())
            rotated = (await scope.ServiceProvider.GetRequiredService<AiTokenService>().RotateAsync(row.Id, "admin", Kit.Ct)).Plain!;
        Assert.Equal(original[..16], rotated[..16]);                                  // same token ID
        Assert.Equal(HttpStatusCode.Unauthorized, (await AiKit.Api(app, original).GetAsync("/api/v1/projects")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await AiKit.Api(app, rotated).GetAsync("/api/v1/projects")).StatusCode);

        await using (var scope = app.Scope())
            Assert.True(await scope.ServiceProvider.GetRequiredService<AiTokenService>().RevokeAsync(row.Id, "admin", Kit.Ct));
        Assert.Equal(HttpStatusCode.Unauthorized, (await AiKit.Api(app, rotated).GetAsync("/api/v1/projects")).StatusCode);
        Unlock();

        var shortLived = await AiKit.IssueAsync(app, [project.Id], days: 30);
        app.Clock.Advance(TimeSpan.FromDays(30));
        Assert.Equal(HttpStatusCode.Unauthorized, (await AiKit.Api(app, shortLived).GetAsync("/api/v1/projects")).StatusCode);

        var reasons = await app.WithDbAsync(db => db.Audit.AsNoTracking().Where(a => a.Action == "ai.auth").OrderBy(a => a.Id).Select(a => a.Detail).ToListAsync());
        Assert.Equal(["wrong-secret via api", "revoked via api", "expired via api"], reasons);
    }

    [Fact]
    public async Task Requests_are_rate_limited_per_token()
    {
        await using var app = new TestApp(await pg.CreateDatabaseAsync(), settings: new Dictionary<string, string?> { ["AiAccess:RequestsPerMinute"] = "3" });
        var project = await Kit.ProjectAsync(app);
        using var first = AiKit.Api(app, await AiKit.IssueAsync(app, [project.Id]));
        using var second = AiKit.Api(app, await AiKit.IssueAsync(app, [project.Id]));
        for (var i = 0; i < 3; i++) Assert.Equal(HttpStatusCode.OK, (await first.GetAsync("/api/v1/projects")).StatusCode);
        var limited = await first.GetAsync("/api/v1/projects");
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.NotNull(limited.Headers.RetryAfter);
        Assert.Equal(HttpStatusCode.OK, (await second.GetAsync("/api/v1/projects")).StatusCode);
        Assert.Single(await Kit.AuditAsync(app, "ai.rate-limit"));
    }

    [Fact]
    public async Task Settings_page_shows_a_new_token_once_and_stores_only_its_hash()
    {
        await using var app = new TestApp(await pg.CreateDatabaseAsync());
        var project = await Kit.ProjectAsync(app);
        await Kit.UserAsync(app, "admin", admin: true);
        var client = await Kit.SignInAsync(app, "admin");

        var page = await client.GetStringAsync("/settings/ai-access");
        var created = await client.PostAsync("/settings/ai-access?handler=Create", new FormUrlEncodedContent(new List<KeyValuePair<string, string>>
        {
            new("Name", "Claude Code on laptop"), new("Client", "Claude Code"), new("ProjectIds", project.Id.ToString()),
            new("Scopes", AiScopes.Monitoring), new("ValidDays", "90"), new("__RequestVerificationToken", Kit.Token(page)),
        }));
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        Assert.True(created.Headers.CacheControl?.NoStore);
        var html = await created.Content.ReadAsStringAsync();
        var token = Regex.Match(html, "pm_[a-z0-9]{12}_[A-Za-z0-9_-]{43}").Value;
        Assert.NotEmpty(token);
        Assert.True(AiTokenFormat.TryParse(token, out var tokenId, out var secret));

        var later = await client.GetStringAsync("/settings/ai-access");
        Assert.Contains("Claude Code on laptop", later);
        Assert.Contains($"pm_{tokenId}_…", later);
        Assert.DoesNotContain(secret, later);

        var stored = await app.WithDbAsync(db => db.Set<AiToken>().AsNoTracking().SingleAsync());
        Assert.Equal(AiTokenFormat.Hash(secret), stored.SecretHash);
        Assert.Equal([project.Id], stored.ProjectIds);

        using var api = AiKit.Api(app, token);
        Assert.Equal(HttpStatusCode.OK, (await api.GetAsync("/api/v1/projects")).StatusCode);
        await using (var mcp = await AiKit.McpAsync(app, token))
            await AiKit.ToolJsonAsync(mcp, "list_projects", []);

        var audit = string.Join('\n', (await app.WithDbAsync(db => db.Audit.AsNoTracking().ToListAsync())).Select(a => $"{a.Actor} {a.Detail}"));
        Assert.DoesNotContain(secret, audit);
        Assert.DoesNotContain(secret, app.Logs.All);
    }

    [Fact]
    public async Task OpenApi_document_describes_the_v1_operations_with_bearer_auth()
    {
        await using var app = new TestApp(await pg.CreateDatabaseAsync());
        var doc = JsonNode.Parse(await AiKit.Api(app, null).GetStringAsync("/api/v1/openapi.json"))!;
        var operations = doc["paths"]!.AsObject().SelectMany(p => p.Value!.AsObject().Select(o => (string)o.Value!["operationId"]!)).Order();
        Assert.Equal(["comparePageLatency", "getExposureSummary", "getIncident", "getProjectOverview", "getSearchMetrics", "listIncidents", "listProjects"], operations);
        Assert.Equal("bearer", (string)doc["components"]!["securitySchemes"]!["bearer"]!["scheme"]!);
        Assert.DoesNotContain(doc["paths"]!.AsObject(), p => p.Key.StartsWith("/p/"));
    }
}
