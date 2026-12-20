using System.Net;
using Microsoft.Extensions.Time.Testing;
using ProjectMonitor.Core.Scheduling;
using ProjectMonitor.Core.Security;
using ProjectMonitor.Features.PageMonitoring.Probing;
using ProjectMonitor.Features.PageMonitoring.Queries;

namespace ProjectMonitor.Tests.Unit;

public class SchedulingAndLockoutTests
{
    [Theory]
    [InlineData(7)]
    [InlineData(14)]
    [InlineData(30)]
    [InlineData(60)]
    public void Ranges_compare_against_the_equal_preceding_period(int days)
    {
        var now = new DateTimeOffset(2026, 12, 20, 13, 47, 31, 500, TimeSpan.Zero);
        var p = Periods.For(days, now);
        var end = new DateTimeOffset(2026, 12, 20, 13, 47, 0, TimeSpan.Zero);
        Assert.Equal(end, p.Current.To);
        Assert.Equal(end.AddDays(-days), p.Current.From);
        Assert.Equal(p.Current.From, p.Previous.To);
        Assert.Equal(end.AddDays(-2 * days), p.Previous.From);
        Assert.Equal(p.Current.Length, p.Previous.Length);
    }

    [Fact]
    public void Only_quick_ranges_are_supported()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Periods.For(90, DateTimeOffset.UtcNow));
        Assert.Equal(30, Periods.Clamp(90));
        Assert.Equal(7, Periods.Clamp(7));
    }

    [Fact]
    public void Slots_are_stable_and_spread_across_the_interval()
    {
        var t = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        var ids = Enumerable.Range(0, 300).Select(_ => Guid.NewGuid()).ToList();
        var phases = ids.Select(id => ScheduleMath.PhaseSeconds(id, 300)).ToList();
        Assert.All(phases, ph => Assert.InRange(ph, 0, 299));
        Assert.True(phases.Distinct().Count() > 150, "phases should be spread, not clustered");

        foreach (var id in ids.Take(20))
        {
            var next = ScheduleMath.NextSlot(id, 300, t);
            Assert.True(next > t && next <= t.AddSeconds(300));
            Assert.Equal(next.AddSeconds(300), ScheduleMath.NextSlot(id, 300, next));       // stable rhythm
            Assert.Equal(next, ScheduleMath.NextSlot(id, 300, next.AddSeconds(-1)));
        }
    }

    [Fact]
    public void Missed_slots_are_skipped_not_backfilled()
    {
        var id = Guid.NewGuid();
        var t = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        var afterDowntime = t.AddMinutes(20);
        var next = ScheduleMath.NextSlot(id, 60, afterDowntime);
        Assert.True(next > afterDowntime && next <= afterDowntime.AddSeconds(60));
    }

    [Fact]
    public void Lockout_escalates_n_times_base_and_caps()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-20T12:00:00Z"));
        var opts = new EscalatingLockoutOptions { Base = TimeSpan.FromMinutes(5), Max = TimeSpan.FromMinutes(12) };
        var lockout = new EscalatingLockout(opts, clock);

        Assert.Null(lockout.RecordFailure("signin", "1.2.3.4"));
        Assert.Null(lockout.RecordFailure("signin", "1.2.3.4"));
        Assert.Equal(TimeSpan.FromMinutes(5), lockout.RecordFailure("signin", "1.2.3.4"));
        Assert.Equal(TimeSpan.FromMinutes(5), lockout.RetryAfter("signin", "1.2.3.4"));
        Assert.Null(lockout.RetryAfter("signin", "5.6.7.8"));           // other sources unaffected
        Assert.Null(lockout.RetryAfter("ai-token", "1.2.3.4"));         // categories are separate

        clock.Advance(TimeSpan.FromMinutes(6));
        Assert.Null(lockout.RetryAfter("signin", "1.2.3.4"));
        lockout.RecordFailure("signin", "1.2.3.4");
        lockout.RecordFailure("signin", "1.2.3.4");
        Assert.Equal(TimeSpan.FromMinutes(10), lockout.RecordFailure("signin", "1.2.3.4"));

        clock.Advance(TimeSpan.FromMinutes(11));
        lockout.RecordFailure("signin", "1.2.3.4");
        lockout.RecordFailure("signin", "1.2.3.4");
        Assert.Equal(TimeSpan.FromMinutes(12), lockout.RecordFailure("signin", "1.2.3.4")); // 15 capped at 12
    }

    [Fact]
    public void Success_resets_failures_and_quiet_period_resets_multiplier()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-20T12:00:00Z"));
        var lockout = new EscalatingLockout(new EscalatingLockoutOptions(), clock);
        lockout.RecordFailure("signin", "ip");
        lockout.RecordFailure("signin", "ip");
        lockout.RecordSuccess("signin", "ip");
        Assert.Null(lockout.RecordFailure("signin", "ip"));             // count restarted

        lockout.RecordFailure("signin", "ip");
        Assert.Equal(TimeSpan.FromMinutes(5), lockout.RecordFailure("signin", "ip"));
        clock.Advance(TimeSpan.FromHours(25));
        lockout.RecordFailure("signin", "ip");
        lockout.RecordFailure("signin", "ip");
        Assert.Equal(TimeSpan.FromMinutes(5), lockout.RecordFailure("signin", "ip")); // n reset after 24 h quiet
    }

    [Theory]
    [InlineData("10.0.0.5", false)]
    [InlineData("172.20.1.1", false)]
    [InlineData("192.168.1.10", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("::1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("::ffff:10.0.0.1", false)]
    [InlineData("93.184.216.34", true)]
    [InlineData("2606:2800:220:1::1", true)]
    public void Probe_refuses_private_and_reserved_addresses(string ip, bool isPublic) =>
        Assert.Equal(isPublic, SafeProbeClient.IsPublic(IPAddress.Parse(ip)));
}
