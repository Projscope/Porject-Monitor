namespace ProjectMonitor.Features.PageMonitoring.Queries;

/// <summary>
/// Metric boundaries: a range of N days is the half-open window [end − N days, end), where end is the
/// query time truncated to the minute (UTC). The comparison period is the equal-length window immediately
/// before it: [end − 2N days, end − N days). Only the quick ranges 7, 14, 30 and 60 days are supported.
/// </summary>
public sealed record Period(DateTimeOffset From, DateTimeOffset To)
{
    public TimeSpan Length => To - From;
}

public sealed record PeriodPair(int Days, Period Current, Period Previous);

public static class Periods
{
    public static readonly int[] QuickRanges = [7, 14, 30, 60];

    public static int Clamp(int? days) => days is { } d && QuickRanges.Contains(d) ? d : 30;

    public static PeriodPair For(int days, DateTimeOffset now)
    {
        if (!QuickRanges.Contains(days)) throw new ArgumentOutOfRangeException(nameof(days), "Use 7, 14, 30 or 60.");
        var end = new DateTimeOffset(now.UtcDateTime.Ticks - now.UtcDateTime.Ticks % TimeSpan.TicksPerMinute, TimeSpan.Zero);
        var mid = end.AddDays(-days);
        return new PeriodPair(days, new Period(mid, end), new Period(mid.AddDays(-days), mid));
    }
}
