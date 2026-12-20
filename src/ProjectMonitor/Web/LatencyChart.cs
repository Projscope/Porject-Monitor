using System.Globalization;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Html;
using ProjectMonitor.Features.PageMonitoring.Queries;

namespace ProjectMonitor.Web;

/// <summary>
/// Server-rendered SVG line chart: daily p95 of the current period (solid) against the previous period
/// (dashed), aligned by day. Days without samples break the line and show as gaps. Hover titles give
/// exact values without JavaScript.
/// </summary>
public static class LatencyChart
{
    private const int W = 900, H = 270, L = 58, R = 14, T = 16, B = 34;

    public static IHtmlContent Render(PeriodPair periods, IReadOnlyList<TrendPoint> current, IReadOnlyList<TrendPoint> previous,
        string timeZone, string label)
    {
        var tz = FindTz(timeZone);
        var firstDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(periods.Current.From, tz).Date);
        var prevFirstDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(periods.Previous.From, tz).Date);
        var days = periods.Days + 1;

        var cur = new double?[days];
        var prev = new double?[days];
        var curN = new long[days];
        foreach (var p in current) { var i = p.Day.DayNumber - firstDay.DayNumber; if (i >= 0 && i < days) { cur[i] = p.P95Ms; curN[i] = p.Samples; } }
        foreach (var p in previous) { var i = p.Day.DayNumber - prevFirstDay.DayNumber; if (i >= 0 && i < days) prev[i] = p.P95Ms; }

        var max = cur.Concat(prev).Where(v => v is not null).Select(v => v!.Value).DefaultIfEmpty(100).Max();
        var step = NiceStep(max / 5);
        var top = Math.Max(step, Math.Ceiling(max / step) * step);

        double X(int i) => L + (W - L - R) * (days == 1 ? 0.5 : (double)i / (days - 1));
        double Y(double v) => T + (H - T - B) * (1 - v / top);

        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"""<svg class="chart" viewBox="0 0 {W} {H}" role="img" aria-label="{WebUtility.HtmlEncode(label)}">""");
        for (var v = 0.0; v <= top + 0.001; v += step)
        {
            var y = Y(v);
            sb.Append(CultureInfo.InvariantCulture, $"""<line class="grid-line" x1="{L}" x2="{W - R}" y1="{y:0.#}" y2="{y:0.#}"/>""");
            sb.Append(CultureInfo.InvariantCulture, $"""<text class="axis" x="{L - 8}" y="{y + 4:0.#}" text-anchor="end">{v:0} ms</text>""");
        }

        var labelEvery = days <= 8 ? 1 : days <= 15 ? 2 : days <= 31 ? 4 : 7;
        for (var i = 0; i < days; i += labelEvery)
        {
            var d = firstDay.AddDays(i);
            sb.Append(CultureInfo.InvariantCulture, $"""<text class="axis" x="{X(i):0.#}" y="{H - 10}" text-anchor="middle">{d.ToString("MMM d", CultureInfo.InvariantCulture)}</text>""");
        }

        for (var i = 0; i < days; i++)
            if (cur[i] is null && firstDay.AddDays(i) <= DateOnly.FromDateTime(DateTime.UtcNow))
                sb.Append(CultureInfo.InvariantCulture, $"""<rect class="gap" x="{X(i) - 4:0.#}" y="{T}" width="8" height="{H - T - B}"><title>{firstDay.AddDays(i):MMM d}: no samples</title></rect>""");

        AppendLine(sb, prev, "prev", X, Y);
        AppendLine(sb, cur, "cur", X, Y);
        for (var i = 0; i < days; i++)
        {
            if (cur[i] is not { } v) continue;
            var prevText = prev[i] is { } pv ? $", previous period {pv:0} ms" : ", no previous-period data";
            sb.Append(CultureInfo.InvariantCulture,
                $"""<circle class="dot" cx="{X(i):0.#}" cy="{Y(v):0.#}" r="{(days > 31 ? 1.6 : 2.4)}"><title>{firstDay.AddDays(i):MMM d}: p95 {v:0} ms ({curN[i]} samples){prevText}</title></circle>""");
        }
        sb.Append("</svg>");
        return new HtmlString(sb.ToString());
    }

    private static void AppendLine(StringBuilder sb, double?[] values, string css, Func<int, double> x, Func<double, double> y)
    {
        var path = new StringBuilder();
        var pen = false;
        for (var i = 0; i < values.Length; i++)
        {
            if (values[i] is not { } v) { pen = false; continue; }
            path.Append(CultureInfo.InvariantCulture, $"{(pen ? 'L' : 'M')}{x(i):0.#},{y(v):0.#} ");
            pen = true;
        }
        if (path.Length > 0) sb.Append(CultureInfo.InvariantCulture, $"""<path class="{css}" d="{path}"/>""");
    }

    private static double NiceStep(double raw)
    {
        if (raw <= 0) return 20;
        var mag = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        var n = raw / mag;
        return (n <= 1 ? 1 : n <= 2 ? 2 : n <= 5 ? 5 : 10) * mag;
    }

    private static TimeZoneInfo FindTz(string id)
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); } catch (TimeZoneNotFoundException) { return TimeZoneInfo.Utc; }
    }
}
