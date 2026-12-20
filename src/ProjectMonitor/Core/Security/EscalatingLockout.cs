using System.Collections.Concurrent;

namespace ProjectMonitor.Core.Security;

public sealed class EscalatingLockoutOptions
{
    public int MaxFailures { get; set; } = 3;
    public TimeSpan Base { get; set; } = TimeSpan.FromMinutes(5);
    public TimeSpan Max { get; set; } = TimeSpan.FromHours(24);
    public TimeSpan FailureWindow { get; set; } = TimeSpan.FromMinutes(15);
    public TimeSpan QuietReset { get; set; } = TimeSpan.FromHours(24);

    /// <summary>Lockout number n lasts n × base, capped at max.</summary>
    public TimeSpan DurationFor(int lockoutNumber) =>
        TimeSpan.FromTicks(Math.Min(Base.Ticks * Math.Max(1, lockoutNumber), Max.Ticks));
}

public sealed record LockedSource(string Category, string Key, DateTimeOffset LockedUntil, int LockoutNumber);

/// <summary>
/// In-memory escalating lockout keyed by (category, source IP): after 3 consecutive failures within the
/// window, the source is locked for n × base (n = its lockout number). Categories keep sign-in and AI
/// token failures apart. One app process, so memory is enough; every event is also audited.
/// </summary>
public sealed class EscalatingLockout(EscalatingLockoutOptions options, TimeProvider clock)
{
    private sealed class State
    {
        public int Failures;
        public int Lockouts;
        public DateTimeOffset LockedUntil;
        public DateTimeOffset LastFailure;
    }

    private readonly ConcurrentDictionary<(string, string), State> _state = new();
    public EscalatingLockoutOptions Options => options;

    public TimeSpan? RetryAfter(string category, string key)
    {
        var now = clock.GetUtcNow();
        return _state.TryGetValue((category, key), out var s) && s.LockedUntil > now ? s.LockedUntil - now : null;
    }

    /// <summary>Records a failure; returns the lockout duration when this failure starts a lockout.</summary>
    public TimeSpan? RecordFailure(string category, string key)
    {
        var s = _state.GetOrAdd((category, key), _ => new State());
        lock (s)
        {
            var now = clock.GetUtcNow();
            if (s.LastFailure != default && now - s.LastFailure > options.QuietReset) s.Lockouts = 0;
            if (s.LastFailure != default && now - s.LastFailure > options.FailureWindow) s.Failures = 0;
            s.LastFailure = now;
            if (++s.Failures < options.MaxFailures) return null;

            s.Failures = 0;
            s.Lockouts++;
            var duration = options.DurationFor(s.Lockouts);
            s.LockedUntil = now + duration;
            return duration;
        }
    }

    public void RecordSuccess(string category, string key)
    {
        if (_state.TryGetValue((category, key), out var s)) lock (s) s.Failures = 0;
    }

    public bool Unlock(string category, string key)
    {
        if (!_state.TryGetValue((category, key), out var s)) return false;
        lock (s) { s.LockedUntil = default; s.Failures = 0; }
        return true;
    }

    public IReadOnlyList<LockedSource> Locked()
    {
        var now = clock.GetUtcNow();
        return _state.Where(kv => kv.Value.LockedUntil > now)
            .Select(kv => new LockedSource(kv.Key.Item1, kv.Key.Item2, kv.Value.LockedUntil, kv.Value.Lockouts))
            .ToList();
    }
}
