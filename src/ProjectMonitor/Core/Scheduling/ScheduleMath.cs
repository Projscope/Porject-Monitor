using System.Buffers.Binary;
using System.Security.Cryptography;

namespace ProjectMonitor.Core.Scheduling;

/// <summary>
/// Regular slots for a resource are <c>epoch + phase + k × interval</c>. The phase is a stable value
/// derived from the resource ID, so pages with the same interval are spread across it (jitter) and a
/// page keeps the same rhythm across restarts. Missed slots are skipped, never back-filled.
/// </summary>
public static class ScheduleMath
{
    public static int PhaseSeconds(Guid resourceId, int intervalSeconds)
    {
        if (intervalSeconds <= 0) return 0;
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(resourceId.ToByteArray(), hash);
        var value = BinaryPrimitives.ReadUInt64LittleEndian(hash);
        return (int)(value % (ulong)intervalSeconds);
    }

    /// <summary>The first regular slot strictly after <paramref name="after"/>.</summary>
    public static DateTimeOffset NextSlot(Guid resourceId, int intervalSeconds, DateTimeOffset after)
    {
        if (intervalSeconds <= 0) throw new ArgumentOutOfRangeException(nameof(intervalSeconds));
        var phase = PhaseSeconds(resourceId, intervalSeconds);
        var t = after.ToUnixTimeSeconds() - phase;
        var k = Math.Floor((double)t / intervalSeconds) + 1;
        var slot = (long)k * intervalSeconds + phase;
        return DateTimeOffset.FromUnixTimeSeconds(slot);
    }
}
