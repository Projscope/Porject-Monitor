using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using ProjectMonitor.Core.Data;
using ProjectMonitor.Core.Incidents;
using ProjectMonitor.Core.Projects;
using ProjectMonitor.Core.Scheduling;
using ProjectMonitor.Features.PageMonitoring.Domain;

namespace ProjectMonitor.Demo;

/// <summary>
/// Seeds a clearly labelled demonstration project with synthetic history. It uses a reserved
/// ".example" domain, is never probed (IsDemo), and is only created when Demo:Seed is true.
/// </summary>
public sealed class DemoSeeder(AppDbContext db, TimeProvider clock, ILogger<DemoSeeder> log)
{
    public const string Slug = "meshdiff-demo";
    private const int Days = 120;
    private const int IntervalSeconds = 900;

    private static readonly (string Path, PagePriority Priority, double BaseMs)[] PagesSpec =
    [
        ("/", PagePriority.Critical, 210), ("/compare", PagePriority.Critical, 320), ("/pricing", PagePriority.Critical, 180),
        ("/sign-in", PagePriority.Critical, 160), ("/docs", PagePriority.Normal, 240), ("/docs/getting-started", PagePriority.Normal, 230),
        ("/docs/stl-format", PagePriority.Normal, 250), ("/docs/volume-delta", PagePriority.Normal, 260), ("/docs/api", PagePriority.Normal, 270),
        ("/blog", PagePriority.Normal, 200), ("/blog/release-2-0", PagePriority.Low, 190), ("/blog/mesh-repair-tips", PagePriority.Low, 195),
        ("/blog/printing-tolerances", PagePriority.Low, 205), ("/examples", PagePriority.Normal, 300), ("/examples/bracket", PagePriority.Normal, 340),
        ("/examples/gear", PagePriority.Normal, 350), ("/about", PagePriority.Low, 150), ("/contact", PagePriority.Low, 155),
        ("/changelog", PagePriority.Normal, 220), ("/status", PagePriority.Normal, 140), ("/privacy", PagePriority.Low, 130),
        ("/terms", PagePriority.Low, 130), ("/download", PagePriority.Normal, 230), ("/faq", PagePriority.Normal, 175),
    ];

    public async Task SeedAsync(CancellationToken ct)
    {
        if (await db.Projects.AnyAsync(p => p.Slug == Slug, ct)) return;
        var now = clock.GetUtcNow();
        var start = now.AddDays(-Days);
        var deployment = now.AddDays(-15);
        var gapFrom = now.AddDays(-20);
        var gapTo = gapFrom.AddHours(3);

        var project = new Project
        {
            Name = "Meshdiff (demo)", Slug = Slug, BaseUrl = "https://meshdiff.example/", IsDemo = true,
            Environment = "demo", TimeZone = "UTC", CreatedAt = start,
        };
        project.Schedule.NormalIntervalSeconds = IntervalSeconds;
        project.Schedule.CriticalIntervalSeconds = IntervalSeconds;
        project.Schedule.LowIntervalSeconds = IntervalSeconds;
        db.Projects.Add(project);
        db.ProjectModules.Add(new ProjectModule { ProjectId = project.Id, Module = Modules.PageMonitoring, Enabled = true, ChangedAt = start });

        var pages = PagesSpec.Select(s => new MonitoredPage
        {
            ProjectId = project.Id, Url = "https://meshdiff.example" + s.Path, Priority = s.Priority,
            Origin = s.Path == "/" ? PageOrigin.Root : PageOrigin.Link, FirstSeenAt = start, LastSeenInDiscoveryAt = now.AddHours(-3),
            LastCheckedAt = now.AddMinutes(-4), LastOutcome = CheckOutcome.Success, LastStatusCode = 200, LastSuccessAt = now.AddMinutes(-4),
        }).ToList();
        db.AddRange(pages);
        foreach (var p in pages)
        {
            db.Add(new PageScheduleSegment { PageId = p.Id, EffectiveFrom = start, IntervalSeconds = IntervalSeconds });
            if (p.Url != "https://meshdiff.example/")
                p.Referrers.Add(new PageReferrer { PageId = p.Id, ReferrerUrl = "https://meshdiff.example/", Kind = PageOrigin.Link, FirstSeenAt = start, LastSeenAt = now });
            db.Jobs.Add(new ScheduledJob
            {
                ProjectId = project.Id, Module = Modules.PageMonitoring, CheckType = CheckTypes.PageProbe, ResourceId = p.Id,
                DueAt = now.AddYears(10), NextScheduledAt = now.AddYears(10), Paused = true, LastOutcome = "demo: not probed",
            });
        }

        var pricing = pages.Single(p => p.Url.EndsWith("/pricing"));
        pricing.LastOutcome = CheckOutcome.HttpError;
        pricing.LastStatusCode = 503;
        pricing.ConsecutiveFailures = 9;
        pricing.LastSuccessAt = now.AddMinutes(-140);

        var open = new Incident
        {
            ProjectId = project.Id, Module = Modules.PageMonitoring, CauseKey = $"page:{pricing.Id}",
            Title = "/pricing returns HTTP 503", Observed = "HTTP 503", Expected = "HTTP 2xx or 3xx",
            OpenedAt = now.AddMinutes(-110), LastFailureAt = now.AddMinutes(-4), LastSuccessBeforeAt = now.AddMinutes(-140), FailureCount = 9,
        };
        open.Resources.Add(new IncidentResource { ResourceId = pricing.Id, Label = pricing.Url, FirstFailedAt = now.AddMinutes(-140), LastFailedAt = now.AddMinutes(-4), LastObserved = "HTTP 503" });
        open.Events.Add(new IncidentEvent { At = now.AddMinutes(-110), Type = "opened", Detail = $"{pricing.Url}: HTTP 503" });
        db.Incidents.Add(open);

        var resolved = new Incident
        {
            ProjectId = project.Id, Module = Modules.PageMonitoring, CauseKey = "unreachable:meshdiff.example",
            Title = "meshdiff.example unreachable", Observed = "network error: ConnectionRefused", Expected = "host reachable",
            Status = IncidentStatus.Resolved, OpenedAt = gapTo, LastFailureAt = gapTo.AddMinutes(20), ResolvedAt = gapTo.AddMinutes(35),
            AcknowledgedAt = gapTo.AddMinutes(10), AcknowledgedBy = "demo", FailureCount = 6,
        };
        foreach (var p in pages.Take(3))
            resolved.Resources.Add(new IncidentResource { ResourceId = p.Id, Label = p.Url, FirstFailedAt = gapTo, LastFailedAt = gapTo.AddMinutes(20), RecoveredAt = gapTo.AddMinutes(35), LastObserved = "network error" });
        resolved.Events.AddRange([
            new IncidentEvent { At = gapTo, Type = "opened", Detail = "https://meshdiff.example/: network error" },
            new IncidentEvent { At = gapTo.AddMinutes(10), Type = "acknowledged", Actor = "demo", Channel = "web" },
            new IncidentEvent { At = gapTo.AddMinutes(35), Type = "recovered", Detail = "All affected resources recovered" },
        ]);
        db.Incidents.Add(resolved);
        await db.SaveChangesAsync(ct);

        // Synthetic observations via COPY: one sample per page per interval, a 3-hour gap, a slowdown after a deployment.
        var rng = new Random(42);
        var conn = (NpgsqlConnection)db.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open) await conn.OpenAsync(ct);
        long rows = 0;
        await using (var writer = await conn.BeginBinaryImportAsync(
            "COPY page_monitoring.observations (run_id, page_id, project_id, at, trigger, outcome, status_code, ttfb_ms, total_ms, probe_id, error) FROM STDIN (FORMAT BINARY)", ct))
        {
            foreach (var (page, spec) in pages.Zip(PagesSpec))
            {
                var phase = ScheduleMath.PhaseSeconds(page.Id, IntervalSeconds);
                for (var t = start.AddSeconds(phase); t < now; t = t.AddSeconds(IntervalSeconds))
                {
                    if (t >= gapFrom && t < gapTo) continue;
                    var slow = t > deployment && (spec.Path is "/" or "/compare" or "/examples" or "/docs") ? 1.5 : 1.0;
                    var noise = Math.Exp(NextGaussian(rng) * 0.22);
                    var spike = rng.NextDouble() < 0.03 ? 1.8 + rng.NextDouble() : 1.0;
                    var total = (int)(spec.BaseMs * slow * noise * spike);
                    var failing = page == pricing && t > now.AddMinutes(-140);
                    var timeout = !failing && rng.NextDouble() < 0.0008;

                    await writer.StartRowAsync(ct);
                    await writer.WriteAsync(Guid.CreateVersion7(), NpgsqlDbType.Uuid, ct);
                    await writer.WriteAsync(page.Id, NpgsqlDbType.Uuid, ct);
                    await writer.WriteAsync(project.Id, NpgsqlDbType.Uuid, ct);
                    await writer.WriteAsync(t, NpgsqlDbType.TimestampTz, ct);
                    await writer.WriteAsync(0, NpgsqlDbType.Integer, ct);
                    if (failing)
                    {
                        await writer.WriteAsync((int)CheckOutcome.HttpError, NpgsqlDbType.Integer, ct);
                        await writer.WriteAsync(503, NpgsqlDbType.Integer, ct);
                        await writer.WriteAsync(90, NpgsqlDbType.Integer, ct);
                        await writer.WriteAsync(95, NpgsqlDbType.Integer, ct);
                        await writer.WriteAsync("demo-probe", NpgsqlDbType.Text, ct);
                        await writer.WriteAsync("HTTP 503", NpgsqlDbType.Text, ct);
                    }
                    else if (timeout)
                    {
                        await writer.WriteAsync((int)CheckOutcome.Timeout, NpgsqlDbType.Integer, ct);
                        await writer.WriteNullAsync(ct);
                        await writer.WriteNullAsync(ct);
                        await writer.WriteAsync(10_000, NpgsqlDbType.Integer, ct);
                        await writer.WriteAsync("demo-probe", NpgsqlDbType.Text, ct);
                        await writer.WriteAsync("no complete response within 10 s", NpgsqlDbType.Text, ct);
                    }
                    else
                    {
                        await writer.WriteAsync((int)CheckOutcome.Success, NpgsqlDbType.Integer, ct);
                        await writer.WriteAsync(200, NpgsqlDbType.Integer, ct);
                        await writer.WriteAsync((int)(total * 0.55), NpgsqlDbType.Integer, ct);
                        await writer.WriteAsync(total, NpgsqlDbType.Integer, ct);
                        await writer.WriteAsync("demo-probe", NpgsqlDbType.Text, ct);
                        await writer.WriteNullAsync(ct);
                    }
                    rows++;
                }
            }
            await writer.CompleteAsync(ct);
        }
        log.LogInformation("Seeded demo project '{Slug}' with {Rows} synthetic observations", Slug, rows);
    }

    private static double NextGaussian(Random r) =>
        Math.Sqrt(-2.0 * Math.Log(1.0 - r.NextDouble())) * Math.Sin(2.0 * Math.PI * r.NextDouble());
}
