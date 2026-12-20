using Microsoft.EntityFrameworkCore;
using ProjectMonitor.Core.Data;
using ProjectMonitor.Core.Projects;
using ProjectMonitor.Core.Scheduling;
using ProjectMonitor.Features.PageMonitoring.Domain;
using ProjectMonitor.Features.PageMonitoring.Probing;

namespace ProjectMonitor.Features.PageMonitoring.Discovery;

/// <summary>
/// Builds the page inventory from robots.txt sitemaps and internal links. Bounded by crawl depth,
/// page count, the project's request rate and response size. Pages that disappear keep their history.
/// </summary>
public sealed class DiscoveryHandler(
    AppDbContext db,
    SafeProbeClient client,
    PageService pages,
    TimeProvider clock,
    ILogger<DiscoveryHandler> log) : IJobHandler
{
    private const int MaxSitemaps = 10;
    private const int MaxReferrersPerPage = 20;

    private static readonly string[] NonPageExtensions =
    [
        ".pdf", ".jpg", ".jpeg", ".png", ".gif", ".webp", ".svg", ".ico", ".css", ".js", ".json", ".xml", ".zip",
        ".gz", ".mp4", ".mp3", ".woff", ".woff2", ".ttf", ".stl", ".obj", ".exe", ".dmg",
    ];

    private sealed class Found
    {
        public PageOrigin Origin;
        public int Depth;
        public int? StatusCode;
        public readonly Dictionary<string, PageOrigin> Referrers = new();
    }

    public async Task RunAsync(JobContext job, CancellationToken ct)
    {
        var project = await db.Projects.AsNoTracking().FirstAsync(p => p.Id == job.Job.ProjectId, ct);
        var started = clock.GetUtcNow();
        var run = new DiscoveryRun { ProjectId = project.Id, StartedAt = started, Trigger = job.Trigger };
        var approved = SafeProbeClient.ApprovedHosts(project);
        var baseUri = new Uri(project.BaseUrl);
        var found = new Dictionary<string, Found>();
        var notes = new List<string>();

        // robots.txt: 404 means "allow all"; an unreachable robots.txt postpones the crawl.
        var robots = RobotsRules.AllowAll;
        var robotsResult = await client.ProbeAsync(new ProbeRequest(new Uri(baseUri, "/robots.txt").AbsoluteUri, project, ReadBody: true), ct);
        run.Requests++;
        if (robotsResult.Outcome == CheckOutcome.Success && robotsResult.Body is not null)
            robots = RobotsRules.Parse(robotsResult.Body);
        else if (robotsResult.StatusCode is >= 400 and < 500) { /* no robots.txt */ }
        else
        {
            notes.Add($"robots.txt unavailable ({robotsResult.Error ?? "HTTP " + robotsResult.StatusCode}); crawl postponed");
            await FinishAsync(job, project, run, found, notes, crawled: false, ct);
            return;
        }

        bool Allowed(string url) =>
            approved.Contains(UrlNormalizer.HostOf(url)) && robots.IsAllowed(url)
            && !NonPageExtensions.Any(ext => new Uri(url).AbsolutePath.EndsWith(ext, StringComparison.OrdinalIgnoreCase));

        void Add(string url, PageOrigin origin, int depth, string? referrer, PageOrigin refKind)
        {
            if (!found.TryGetValue(url, out var f))
            {
                if (found.Count >= project.Crawl.MaxPages) return;
                f = new Found { Origin = origin, Depth = depth };
                found[url] = f;
            }
            else if (depth < f.Depth) f.Depth = depth;
            if (referrer is not null && f.Referrers.Count < MaxReferrersPerPage) f.Referrers.TryAdd(referrer, refKind);
        }

        var root = UrlNormalizer.Normalize(project.BaseUrl)!;
        Add(root, PageOrigin.Root, 0, null, PageOrigin.Root);

        // Sitemaps from robots.txt, plus the conventional location.
        var sitemapQueue = new Queue<string>(robots.Sitemaps.Count > 0 ? robots.Sitemaps : [new Uri(baseUri, "/sitemap.xml").AbsoluteUri]);
        var seenSitemaps = new HashSet<string>();
        while (sitemapQueue.Count > 0 && seenSitemaps.Count < MaxSitemaps)
        {
            var sm = UrlNormalizer.Normalize(sitemapQueue.Dequeue());
            if (sm is null || !seenSitemaps.Add(sm) || !approved.Contains(UrlNormalizer.HostOf(sm))) continue;
            var r = await client.ProbeAsync(new ProbeRequest(sm, project, ReadBody: true), ct);
            run.Requests++;
            if (r.Outcome != CheckOutcome.Success || r.Body is null)
            {
                if (robots.Sitemaps.Count > 0) notes.Add($"sitemap {sm} returned {r.Error ?? "HTTP " + r.StatusCode}");
                continue;
            }
            var parsed = SitemapParser.Parse(r.Body);
            foreach (var nested in parsed.NestedSitemaps) sitemapQueue.Enqueue(nested);
            foreach (var loc in parsed.Pages)
                if (UrlNormalizer.Normalize(loc, new Uri(sm)) is { } u && Allowed(u))
                    Add(u, PageOrigin.Sitemap, 1, sm, PageOrigin.Sitemap);
        }

        // Breadth-first crawl of internal links.
        var queue = new Queue<string>(found.OrderBy(kv => kv.Value.Depth).Select(kv => kv.Key));
        var fetched = new HashSet<string>();
        while (queue.Count > 0 && fetched.Count < project.Crawl.MaxPages)
        {
            ct.ThrowIfCancellationRequested();
            var url = queue.Dequeue();
            if (!fetched.Add(url)) continue;
            var f = found[url];
            var r = await client.ProbeAsync(new ProbeRequest(url, project, ReadBody: true), ct);
            run.Requests++;
            f.StatusCode = r.StatusCode;
            if (r.StatusCode >= 400 || r.Outcome is CheckOutcome.NetworkError or CheckOutcome.Timeout) run.BrokenLinks++;
            if (r.Outcome != CheckOutcome.Success || r.Body is null || f.Depth >= project.Crawl.MaxDepth) continue;
            if (r.ContentType is not null && !r.ContentType.Contains("html", StringComparison.OrdinalIgnoreCase)) continue;

            var pageUri = new Uri(r.FinalUrl ?? url);
            foreach (var link in UrlNormalizer.ExtractLinks(r.Body, pageUri).Distinct())
            {
                if (!Allowed(link)) continue;
                var isNew = !found.ContainsKey(link);
                Add(link, PageOrigin.Link, f.Depth + 1, url, PageOrigin.Link);
                if (isNew && found.ContainsKey(link)) queue.Enqueue(link);
            }
        }
        if (found.Count >= project.Crawl.MaxPages) notes.Add($"page limit of {project.Crawl.MaxPages} reached");

        await FinishAsync(job, project, run, found, notes, crawled: true, ct);
    }

    private async Task FinishAsync(JobContext job, Project project, DiscoveryRun run, Dictionary<string, Found> found,
        List<string> notes, bool crawled, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var existing = await db.Set<MonitoredPage>().Include(p => p.Referrers)
            .Where(p => p.ProjectId == project.Id).ToDictionaryAsync(p => p.Url, ct);

        foreach (var (url, f) in found)
        {
            if (!existing.TryGetValue(url, out var page))
            {
                page = new MonitoredPage
                {
                    ProjectId = project.Id, Url = url, Origin = f.Origin, FirstSeenAt = now,
                    Priority = f.Origin == PageOrigin.Root ? PagePriority.Critical : PagePriority.Normal,
                };
                db.Add(page);
                existing[url] = page;
                run.NewPages++;
                await pages.ApplyScheduleAsync(project, page, dueNow: false, ct);
            }
            page.LastSeenInDiscoveryAt = now;
            page.MissingFromDiscovery = false;
            foreach (var (refUrl, kind) in f.Referrers)
            {
                var r = page.Referrers.FirstOrDefault(x => x.ReferrerUrl == refUrl);
                if (r is null)
                {
                    if (page.Referrers.Count < MaxReferrersPerPage)
                        page.Referrers.Add(new PageReferrer { PageId = page.Id, ReferrerUrl = refUrl, Kind = kind, FirstSeenAt = now, LastSeenAt = now });
                }
                else r.LastSeenAt = now;
            }
        }

        if (crawled)
        {
            foreach (var page in existing.Values.Where(p => p.Origin != PageOrigin.Manual && !found.ContainsKey(p.Url) && !p.MissingFromDiscovery))
            {
                page.MissingFromDiscovery = true;
                run.MissingPages++;
            }
        }

        run.PagesFound = found.Count;
        run.FinishedAt = now;
        run.Notes = notes.Count == 0 ? null : string.Join("; ", notes);
        db.Add(run);
        await db.SaveChangesAsync(ct);

        var interval = Math.Max(1, project.Schedule.RediscoveryIntervalHours) * 3600;
        var next = ScheduleMath.NextSlot(project.Id, interval, now);
        if (!await job.CompleteAsync(db, next, next, JobTrigger.Scheduled, $"found {run.PagesFound}, new {run.NewPages}", ct))
        {
            await tx.RollbackAsync(ct);
            log.LogWarning("Discovery for {Project} lost its lease; results discarded", project.Id);
            return;
        }
        await tx.CommitAsync(ct);
        log.LogInformation("Discovery for {Project}: {Found} pages, {New} new, {Missing} missing, {Broken} broken, {Requests} requests",
            project.Slug, run.PagesFound, run.NewPages, run.MissingPages, run.BrokenLinks, run.Requests);
    }
}
