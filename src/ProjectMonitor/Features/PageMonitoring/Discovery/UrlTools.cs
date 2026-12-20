using System.Net;
using System.Text.RegularExpressions;
using System.Xml;

namespace ProjectMonitor.Features.PageMonitoring.Discovery;

public static partial class UrlNormalizer
{
    private static readonly HashSet<string> TrackingParams = new(StringComparer.OrdinalIgnoreCase)
    {
        "gclid", "fbclid", "msclkid", "mc_cid", "mc_eid", "_ga", "ref",
    };

    /// <summary>
    /// Canonical form used for deduplication: http(s) only, lower-case scheme and host, default port
    /// removed, empty path becomes "/", dot segments resolved, fragment dropped, tracking parameters
    /// (utm_*, gclid, ...) removed and remaining query parameters sorted.
    /// </summary>
    public static string? Normalize(string raw, Uri? baseUri = null)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        raw = WebUtility.HtmlDecode(raw.Trim());
        if (raw.StartsWith('#') || raw.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)
            || raw.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)
            || raw.StartsWith("tel:", StringComparison.OrdinalIgnoreCase)
            || raw.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            return null;

        Uri? uri;
        if (baseUri is null) { if (!Uri.TryCreate(raw, UriKind.Absolute, out uri)) return null; }
        else if (!Uri.TryCreate(baseUri, raw, out uri)) return null;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return null;

        var query = uri.Query.TrimStart('?');
        var kept = query.Length == 0
            ? []
            : query.Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Where(p =>
                {
                    var name = p.Split('=', 2)[0];
                    return !name.StartsWith("utm_", StringComparison.OrdinalIgnoreCase) && !TrackingParams.Contains(name);
                })
                .Order(StringComparer.Ordinal)
                .ToArray();

        var path = uri.AbsolutePath.Length == 0 ? "/" : uri.AbsolutePath;
        var port = uri.IsDefaultPort ? "" : ":" + uri.Port;
        var q = kept.Length == 0 ? "" : "?" + string.Join('&', kept);
        return $"{uri.Scheme}://{uri.IdnHost.ToLowerInvariant()}{port}{path}{q}";
    }

    public static string HostOf(string url) => new Uri(url).IdnHost.ToLowerInvariant();

    public static string DisplayPath(string url)
    {
        var u = new Uri(url);
        return u.PathAndQuery;
    }

    /// <summary>Extracts followable links from HTML. Links marked rel="nofollow" are skipped.</summary>
    public static IEnumerable<string> ExtractLinks(string html, Uri pageUri)
    {
        var baseUri = pageUri;
        var baseMatch = BaseHrefRegex().Match(html);
        if (baseMatch.Success && Uri.TryCreate(pageUri, WebUtility.HtmlDecode(baseMatch.Groups["href"].Value), out var b))
            baseUri = b;

        foreach (Match m in AnchorRegex().Matches(html))
        {
            var tag = m.Value;
            if (NoFollowRegex().IsMatch(tag)) continue;
            var href = HrefRegex().Match(tag);
            if (!href.Success) continue;
            var value = href.Groups["q"].Success ? href.Groups["q"].Value : href.Groups["u"].Value;
            var normalized = Normalize(value, baseUri);
            if (normalized is not null) yield return normalized;
        }
    }

    [GeneratedRegex(@"<a\s[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex AnchorRegex();
    [GeneratedRegex("""\shref\s*=\s*(?:["'](?<q>[^"']*)["']|(?<u>[^\s>]+))""", RegexOptions.IgnoreCase)]
    private static partial Regex HrefRegex();
    [GeneratedRegex("""rel\s*=\s*["'][^"']*\bnofollow\b""", RegexOptions.IgnoreCase)]
    private static partial Regex NoFollowRegex();
    [GeneratedRegex("""<base\s[^>]*href\s*=\s*["'](?<href>[^"']+)["']""", RegexOptions.IgnoreCase)]
    private static partial Regex BaseHrefRegex();
}

/// <summary>robots.txt rules for our user agent (falls back to the "*" group). Longest match wins; Allow wins ties.</summary>
public sealed class RobotsRules
{
    public const string UserAgentToken = "projectmonitor";
    private readonly List<(bool Allow, Regex Pattern, int Length)> _rules = [];
    public List<string> Sitemaps { get; } = [];
    public static RobotsRules AllowAll { get; } = new();

    public static RobotsRules Parse(string text)
    {
        var groups = new List<(List<string> Agents, List<(bool, string)> Rules)>();
        var sitemaps = new List<string>();
        (List<string> Agents, List<(bool, string)> Rules)? current = null;
        var lastWasAgent = false;

        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Split('#', 2)[0].Trim();
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var key = line[..colon].Trim().ToLowerInvariant();
            var value = line[(colon + 1)..].Trim();
            switch (key)
            {
                case "user-agent":
                    if (current is null || !lastWasAgent)
                    {
                        current = ([], []);
                        groups.Add(current.Value);
                    }
                    current.Value.Agents.Add(value.ToLowerInvariant());
                    lastWasAgent = true;
                    break;
                case "allow" or "disallow":
                    lastWasAgent = false;
                    if (current is not null && value.Length > 0) current.Value.Rules.Add((key == "allow", value));
                    break;
                case "sitemap":
                    sitemaps.Add(value);
                    break;
                default:
                    lastWasAgent = false;
                    break;
            }
        }

        var chosen = groups.FirstOrDefault(g => g.Agents.Any(a => UserAgentToken.Contains(a) && a != "*"));
        if (chosen.Agents is null) chosen = groups.FirstOrDefault(g => g.Agents.Contains("*"));

        var rules = new RobotsRules();
        rules.Sitemaps.AddRange(sitemaps);
        if (chosen.Rules is not null)
            foreach (var (allow, pattern) in chosen.Rules)
                rules._rules.Add((allow, ToRegex(pattern), pattern.Length));
        return rules;
    }

    public bool IsAllowed(string url)
    {
        var path = new Uri(url).PathAndQuery;
        (bool Allow, int Length)? best = null;
        foreach (var r in _rules)
        {
            if (!r.Pattern.IsMatch(path)) continue;
            if (best is null || r.Length > best.Value.Length || (r.Length == best.Value.Length && r.Allow))
                best = (r.Allow, r.Length);
        }
        return best?.Allow ?? true;
    }

    private static Regex ToRegex(string pattern)
    {
        var anchored = pattern.EndsWith('$');
        var body = Regex.Escape(anchored ? pattern[..^1] : pattern).Replace(@"\*", ".*");
        return new Regex("^" + body + (anchored ? "$" : ""), RegexOptions.CultureInvariant);
    }
}

public static class SitemapParser
{
    public sealed record Result(List<string> Pages, List<string> NestedSitemaps);

    public static Result Parse(string xml)
    {
        var pages = new List<string>();
        var nested = new List<string>();
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        using var reader = XmlReader.Create(new StringReader(xml), settings);
        var parent = "";
        try
        {
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element) continue;
                if (reader.LocalName is "url" or "sitemap") parent = reader.LocalName;
                else if (reader.LocalName == "loc")
                {
                    var loc = reader.ReadElementContentAsString().Trim();
                    (parent == "sitemap" ? nested : pages).Add(loc);
                }
            }
        }
        catch (XmlException) { /* partial sitemap: keep what was read */ }
        return new Result(pages, nested);
    }
}
