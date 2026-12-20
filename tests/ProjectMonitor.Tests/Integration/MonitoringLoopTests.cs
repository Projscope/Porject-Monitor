using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ProjectMonitor.Core.Incidents;
using ProjectMonitor.Core.Projects;
using ProjectMonitor.Features.PageMonitoring.Domain;

namespace ProjectMonitor.Tests.Integration;

/// <summary>
/// The slice-1 loop against a site under our control: registration → discovery → checks → history →
/// incident → acknowledgement-independent recovery, including a restart in the middle of an incident.
/// </summary>
[Collection("pg")]
public class MonitoringLoopTests(PostgresServer pg)
{
    private static readonly TimeSpan Step = TimeSpan.FromSeconds(30);

    internal static async Task<Project> RegisterAsync(TestApp app, Uri baseUri, int intervalSeconds = 60)
    {
        await using var scope = app.Scope();
        var (project, error) = await scope.ServiceProvider.GetRequiredService<ProjectService>().RegisterAsync(
            new RegisterProject("Fixture", baseUri.ToString(), "test", [], "UTC", AllowPrivateAddresses: true, intervalSeconds),
            "tester", CancellationToken.None);
        Assert.Null(error);
        return project!;
    }

    [Fact]
    public async Task Discovery_finds_pages_once_respects_robots_and_records_broken_link_referrer()
    {
        await using var site = await FixtureSite.StartAsync();
        await using var app = new TestApp(await pg.CreateDatabaseAsync());
        var project = await RegisterAsync(app, site.BaseUri);

        await app.Worker.RunDueOnceAsync(CancellationToken.None);   // the discovery job is due at registration

        var pages = await app.WithDbAsync(db => db.Set<MonitoredPage>().AsNoTracking()
            .Where(p => p.ProjectId == project.Id).Include(p => p.Referrers).ToListAsync());
        var paths = pages.Select(p => new Uri(p.Url).AbsolutePath).Order().ToList();

        // about.html is linked three ways (plain, #fragment, ?utm_source=) and stored once.
        Assert.Equal(["/", "/about.html", "/docs/", "/docs/intro.html", "/missing.html", "/pricing.html"], paths);
        Assert.DoesNotContain(pages, p => p.Url.Contains("/private/"));        // robots.txt Disallow
        Assert.DoesNotContain(pages, p => p.Url.EndsWith(".pdf"));             // not an HTML page
        Assert.DoesNotContain(pages, p => p.Url.Contains("example.org"));      // not an approved host

        var pricing = pages.Single(p => p.Url.EndsWith("/pricing.html"));
        Assert.Equal(PageOrigin.Sitemap, pricing.Origin);

        var missing = pages.Single(p => p.Url.EndsWith("/missing.html"));
        Assert.Contains(missing.Referrers, r => r.ReferrerUrl == site.BaseUri.ToString() && r.Kind == PageOrigin.Link);

        var run = await app.WithDbAsync(db => db.Set<DiscoveryRun>().AsNoTracking().SingleAsync(r => r.ProjectId == project.Id));
        Assert.NotNull(run.FinishedAt);
        Assert.Equal(6, run.PagesFound);
        Assert.Equal(1, run.BrokenLinks);

        // Each page has a probe job and an open schedule segment, so coverage can be computed from day one.
        var jobs = await app.WithDbAsync(db => db.Jobs.CountAsync(j => j.ProjectId == project.Id && j.CheckType == "page-probe" && !j.Paused));
        Assert.Equal(6, jobs);
    }

    [Fact]
    public async Task Failure_opens_one_incident_survives_restart_resolves_on_recovery_and_reopens_as_new()
    {
        await using var site = await FixtureSite.StartAsync();
        var cs = await pg.CreateDatabaseAsync();
        var app = new TestApp(cs);
        var clock = app.Clock;
        var project = await RegisterAsync(app, site.BaseUri);

        Task<List<Incident>> Incidents(TestApp a) => a.WithDbAsync(db => db.Incidents.AsNoTracking()
            .Include(i => i.Resources).Include(i => i.Events).Where(i => i.ProjectId == project.Id).OrderBy(i => i.Number).ToListAsync());

        // 1. /missing.html returns 404: a first failure, a 30 s re-check, then the threshold (3) opens an incident.
        await app.RunUntilAsync(async () => (await Incidents(app)).Count > 0, Step);
        var incident = Assert.Single(await Incidents(app));
        Assert.Equal(IncidentStatus.Open, incident.Status);
        Assert.Equal("/missing.html returns HTTP 404", incident.Title);
        Assert.Equal(3, incident.FailureCount);
        var resource = Assert.Single(incident.Resources);

        var failures = await app.WithDbAsync(db => db.Set<PageObservation>().AsNoTracking()
            .Where(o => o.PageId == resource.ResourceId).OrderBy(o => o.At).ToListAsync());
        Assert.Equal(3, failures.Count);
        Assert.All(failures, o => Assert.Equal(CheckOutcome.HttpError, o.Outcome));
        Assert.Contains(failures, o => o.Trigger == Core.Scheduling.JobTrigger.Recheck);
        Assert.Equal(failures[0].At, resource.FirstFailedAt);                        // evidence starts at the first failure
        Assert.Equal(["first-failure", "opened"], incident.Events.OrderBy(e => e.At).ThenBy(e => e.Id).Select(e => e.Type));

        var opened = await app.WithDbAsync(db => db.Outbox.AsNoTracking().Where(m => m.DedupKey.StartsWith($"incident:{incident.Id}:opened")).ToListAsync());
        var message = Assert.Single(opened);
        Assert.NotNull(message.SentAt);

        // 2. Repeated failures update the same incident; no duplicate alert.
        for (var i = 0; i < 4; i++) { clock.Advance(Step); await app.Worker.RunDueOnceAsync(CancellationToken.None); }
        incident = Assert.Single(await Incidents(app));
        Assert.True(incident.FailureCount > 3);

        // 3. Restart the app mid-incident: still one incident, no second "opened" notification.
        await app.DisposeAsync();
        app = new TestApp(cs, clock);
        for (var i = 0; i < 4; i++) { clock.Advance(Step); await app.Worker.RunDueOnceAsync(CancellationToken.None); }
        incident = Assert.Single(await Incidents(app));
        Assert.NotEqual(IncidentStatus.Resolved, incident.Status);
        Assert.Equal(1, await app.WithDbAsync(db => db.Outbox.CountAsync(m => m.DedupKey.Contains(":opened:"))));

        // 4. Recovery resolves it automatically and sends one recovery notification.
        site.StatusOverrides["/missing.html"] = 200;
        await app.RunUntilAsync(async () => (await Incidents(app)).Single().Status == IncidentStatus.Resolved, Step);
        incident = (await Incidents(app)).Single();
        Assert.NotNull(incident.ResolvedAt);
        Assert.NotNull(incident.Resources.Single().RecoveredAt);
        Assert.Equal(1, await app.WithDbAsync(db => db.Outbox.CountAsync(m => m.DedupKey.StartsWith($"incident:{incident.Id}:resolved"))));

        // 5. A later outage is a new incident; the resolved one keeps its history.
        site.StatusOverrides.TryRemove("/missing.html", out _);
        await app.RunUntilAsync(async () => (await Incidents(app)).Count == 2, Step);
        var all = await Incidents(app);
        Assert.Equal(IncidentStatus.Resolved, all[0].Status);
        Assert.Equal(IncidentStatus.Open, all[1].Status);
        Assert.True(all[1].Number > all[0].Number);

        // Healthy pages never opened anything, and every check is in history.
        Assert.All(all, i => Assert.EndsWith("/missing.html", i.Resources.Single().Label));
        var healthy = await app.WithDbAsync(db => db.Set<PageObservation>().CountAsync(o => o.ProjectId == project.Id && o.Outcome == CheckOutcome.Success));
        Assert.True(healthy > 10);
        await app.DisposeAsync();
    }

    [Fact]
    public async Task Acknowledging_keeps_checks_running()
    {
        await using var site = await FixtureSite.StartAsync();
        await using var app = new TestApp(await pg.CreateDatabaseAsync());
        var project = await RegisterAsync(app, site.BaseUri);
        await app.RunUntilAsync(() => app.WithDbAsync(db => db.Incidents.AnyAsync(i => i.ProjectId == project.Id)), Step);

        await using (var scope = app.Scope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Core.Data.AppDbContext>();
            var id = await db.Incidents.Where(i => i.ProjectId == project.Id).Select(i => i.Id).SingleAsync();
            Assert.True(await scope.ServiceProvider.GetRequiredService<IncidentService>().AcknowledgeAsync(db, id, "tester", "dashboard", CancellationToken.None));
            await db.SaveChangesAsync();   // the service joins the caller's unit of work, as the dashboard handler does
        }

        var before = await app.WithDbAsync(db => db.Set<PageObservation>().CountAsync(o => o.ProjectId == project.Id));
        for (var i = 0; i < 4; i++) { app.Clock.Advance(Step); await app.Worker.RunDueOnceAsync(CancellationToken.None); }
        var after = await app.WithDbAsync(db => db.Set<PageObservation>().CountAsync(o => o.ProjectId == project.Id));
        Assert.True(after > before);
        var incident = await app.WithDbAsync(db => db.Incidents.SingleAsync(i => i.ProjectId == project.Id));
        Assert.Equal(IncidentStatus.Acknowledged, incident.Status);
        Assert.Equal("tester", incident.AcknowledgedBy);
    }
}
