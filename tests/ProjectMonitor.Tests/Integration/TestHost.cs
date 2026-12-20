using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using ProjectMonitor.Core.Data;
using ProjectMonitor.Core.Scheduling;
using Testcontainers.PostgreSql;

namespace ProjectMonitor.Tests.Integration;

/// <summary>
/// One PostgreSQL 16 server for the whole run. Set PM_TEST_PG to a connection string for a server where
/// the user may CREATE DATABASE (for example a local scratch instance); otherwise a Testcontainers
/// postgres:16 container is started, which needs Docker.
/// </summary>
public sealed class PostgresServer : IAsyncLifetime
{
    private PostgreSqlContainer? _container;
    public string AdminConnectionString { get; private set; } = "";

    public async Task InitializeAsync()
    {
        var external = Environment.GetEnvironmentVariable("PM_TEST_PG");
        if (!string.IsNullOrWhiteSpace(external))
        {
            AdminConnectionString = external;
            return;
        }
        try
        {
            _container = new PostgreSqlBuilder().WithImage("postgres:16-bookworm").Build();
            await _container.StartAsync();
            AdminConnectionString = _container.GetConnectionString();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                "PostgreSQL integration tests need Docker (Testcontainers) or PM_TEST_PG set to a server connection string.", ex);
        }
    }

    /// <summary>A fresh, empty database for one test.</summary>
    public async Task<string> CreateDatabaseAsync()
    {
        var name = "pm_test_" + Guid.NewGuid().ToString("N")[..12];
        await using var conn = new NpgsqlConnection(AdminConnectionString);
        await conn.OpenAsync();
        await using (var cmd = new NpgsqlCommand($"CREATE DATABASE {name}", conn)) await cmd.ExecuteNonQueryAsync();
        return new NpgsqlConnectionStringBuilder(AdminConnectionString) { Database = name, Pooling = false }.ConnectionString;
    }

    public async Task DisposeAsync()
    {
        if (_container is not null) await _container.DisposeAsync();
    }
}

[CollectionDefinition("pg")]
public sealed class PostgresCollection : ICollectionFixture<PostgresServer>;

/// <summary>
/// The real app (Program) against a test database, with a controllable clock and the background loop off:
/// tests drive the scheduler through <see cref="MonitoringWorker.RunDueOnceAsync"/>, which uses the same
/// claim SQL, dispatch and handlers as production.
/// </summary>
public sealed class TestApp : WebApplicationFactory<Program>
{
    public string ConnectionString { get; }
    public FakeTimeProvider Clock { get; }
    /// <summary>Every log line the app wrote, at all levels (console output stays at Warning).</summary>
    public LogCapture Logs { get; } = new();
    private readonly IReadOnlyDictionary<string, string?> _settings;
    private readonly string _keys = Path.Combine(Path.GetTempPath(), "pm-test-keys", Guid.NewGuid().ToString("N"));

    public TestApp(string connectionString, FakeTimeProvider? clock = null, IReadOnlyDictionary<string, string?>? settings = null)
    {
        ConnectionString = connectionString;
        _settings = settings ?? new Dictionary<string, string?>();
        ClientOptions.BaseAddress = new Uri("https://localhost");   // the auth cookie is Secure
        ClientOptions.AllowAutoRedirect = false;
        // Whole seconds: PostgreSQL keeps microseconds, so sub-microsecond ticks would not round-trip.
        Clock = clock ?? new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:Monitor", ConnectionString);
        builder.UseSetting("Worker:Enabled", "false");
        builder.UseSetting("Demo:Seed", "false");
        builder.UseSetting("Backup:RequirePreMigrationBackup", "false");
        builder.UseSetting("DataProtection:KeysPath", _keys);
        builder.UseSetting("Logging:LogLevel:Default", "Debug");
        builder.UseSetting("Logging:LogLevel:Microsoft.EntityFrameworkCore", "Warning");
        builder.UseSetting("Logging:Console:LogLevel:Default", "Warning");
        builder.UseSetting("Logging:Debug:LogLevel:Default", "None");
        builder.UseSetting("Channels:ListenersEnabled", "false");
        builder.UseSetting("Channels:AllowInsecurePushEndpoints", "true");
        builder.UseSetting("App:PublicUrl", "https://pm.test");
        foreach (var (key, value) in _settings) builder.UseSetting(key, value);
        builder.ConfigureLogging(l => l.AddProvider(Logs));
        builder.ConfigureTestServices(s => s.AddSingleton<TimeProvider>(Clock));
    }

    public MonitoringWorker Worker => Services.GetServices<IHostedService>().OfType<MonitoringWorker>().Single();
    public T Hosted<T>() where T : IHostedService => Services.GetServices<IHostedService>().OfType<T>().Single();

    public AsyncServiceScope Scope() => Services.CreateAsyncScope();

    public async Task<T> WithDbAsync<T>(Func<AppDbContext, Task<T>> f)
    {
        await using var scope = Scope();
        return await f(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    /// <summary>Advance the clock and run whatever is due, repeatedly, until <paramref name="until"/> holds.</summary>
    public async Task RunUntilAsync(Func<Task<bool>> until, TimeSpan step, int maxSteps = 40)
    {
        for (var i = 0; i < maxSteps; i++)
        {
            await Worker.RunDueOnceAsync(CancellationToken.None);
            if (await until()) return;
            Clock.Advance(step);
        }
        throw new TimeoutException($"Condition not reached after {maxSteps} steps of {step}.");
    }
}

/// <summary>
/// deploy/fixture-site served by Kestrel on 127.0.0.1 with an ephemeral port. Tests can force a status
/// code for a path to simulate an outage and its recovery.
/// </summary>
public sealed class FixtureSite : IAsyncDisposable
{
    private readonly WebApplication _app;
    public ConcurrentDictionary<string, int> StatusOverrides { get; } = new();
    public Uri BaseUri { get; }

    private FixtureSite(WebApplication app, Uri baseUri) { _app = app; BaseUri = baseUri; }

    public static async Task<FixtureSite> StartAsync()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "fixture-site");
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        FixtureSite? site = null;
        app.Use(async (ctx, next) =>
        {
            if (site!.StatusOverrides.TryGetValue(ctx.Request.Path.Value ?? "/", out var code))
            {
                ctx.Response.StatusCode = code;
                ctx.Response.ContentType = "text/html";
                await ctx.Response.WriteAsync($"<html><body>forced {code}</body></html>");
                return;
            }
            await next();
        });
        var files = new PhysicalFileProvider(root);
        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
        app.UseStaticFiles(new StaticFileOptions { FileProvider = files });
        await app.StartAsync();
        site = new FixtureSite(app, new Uri(app.Urls.First().TrimEnd('/') + "/"));
        return site;
    }

    public Uri Url(string path) => new(BaseUri, path);

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();
}
