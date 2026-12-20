using ProjectMonitor.Features.PageMonitoring.Discovery;

namespace ProjectMonitor.Tests.Unit;

public class DiscoveryParsingTests
{
    [Theory]
    [InlineData("HTTP://Example.COM", "http://example.com/")]
    [InlineData("https://example.com:443/a/../b/?utm_source=x&b=2&a=1#frag", "https://example.com/b/?a=1&b=2")]
    [InlineData("https://example.com/about?gclid=1", "https://example.com/about")]
    [InlineData("http://example.com:8080/x", "http://example.com:8080/x")]
    public void Normalizes_for_deduplication(string raw, string expected) =>
        Assert.Equal(expected, UrlNormalizer.Normalize(raw));

    [Theory]
    [InlineData("mailto:a@b.c")]
    [InlineData("javascript:void(0)")]
    [InlineData("#top")]
    [InlineData("ftp://example.com/file")]
    public void Rejects_non_page_links(string raw) => Assert.Null(UrlNormalizer.Normalize(raw, new Uri("https://example.com/")));

    [Fact]
    public void Extracts_links_relative_to_page_and_skips_nofollow()
    {
        const string html = """
            <a href="/a">A</a> <a class=x href='b.html'>B</a> <a href=c>C</a>
            <a rel="nofollow" href="/hidden">H</a> <a href="/a#x">A again</a>
            """;
        var links = UrlNormalizer.ExtractLinks(html, new Uri("https://example.com/docs/")).ToList();
        Assert.Equal(["https://example.com/a", "https://example.com/docs/b.html", "https://example.com/docs/c", "https://example.com/a"], links);
    }

    [Fact]
    public void Robots_longest_match_wins_and_allow_breaks_ties()
    {
        var rules = RobotsRules.Parse("""
            User-agent: other
            Disallow: /

            User-agent: *
            Disallow: /private/
            Allow: /private/public-*.html$
            Sitemap: https://example.com/sm.xml
            """);
        Assert.True(rules.IsAllowed("https://example.com/"));
        Assert.False(rules.IsAllowed("https://example.com/private/x.html"));
        Assert.True(rules.IsAllowed("https://example.com/private/public-1.html"));
        Assert.Equal(["https://example.com/sm.xml"], rules.Sitemaps);
    }

    [Fact]
    public void Robots_prefers_our_user_agent_group()
    {
        var rules = RobotsRules.Parse("User-agent: *\nDisallow: /\n\nUser-agent: ProjectMonitor\nDisallow: /admin\n");
        Assert.True(rules.IsAllowed("https://example.com/page"));
        Assert.False(rules.IsAllowed("https://example.com/admin/x"));
    }

    [Fact]
    public void Parses_sitemap_and_sitemap_index()
    {
        var urlset = SitemapParser.Parse("""<urlset xmlns="http://www.sitemaps.org/schemas/sitemap/0.9"><url><loc> https://e.com/a </loc></url><url><loc>/b</loc></url></urlset>""");
        Assert.Equal(["https://e.com/a", "/b"], urlset.Pages);
        var index = SitemapParser.Parse("""<sitemapindex><sitemap><loc>https://e.com/s1.xml</loc></sitemap></sitemapindex>""");
        Assert.Equal(["https://e.com/s1.xml"], index.NestedSitemaps);
    }

    [Fact]
    public void Sitemap_parser_refuses_dtds()
    {
        var r = SitemapParser.Parse("""<?xml version="1.0"?><!DOCTYPE x [<!ENTITY e SYSTEM "file:///etc/passwd">]><urlset><url><loc>&e;</loc></url></urlset>""");
        Assert.Empty(r.Pages);
    }
}
