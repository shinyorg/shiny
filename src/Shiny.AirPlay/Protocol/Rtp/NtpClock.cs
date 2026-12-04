using System.Buffers.Binary;
using System.Diagnostics;

namespace Shiny.AirPlay.Protocol.Rtp;


/// <summary>
/// A monotonic NTP (seconds since 1900, 32.32 fixed point) clock: wall time sampled once, advanced by
/// <see cref="Stopwatch"/> so it never jumps.
/// </summary>
internal static class NtpClock
{
    static readonly DateTime NtpEpoch = new(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    static readonly long baseTicks = (DateTime.UtcNow - NtpEpoch).Ticks;
    static readonly long baseTimestamp = Stopwatch.GetTimestamp();


    public static ulong Now()
    {
        var elapsed = Stopwatch.GetElapsedTime(baseTimestamp).Ticks;
        return FromTicks(baseTicks + elapsed);
    }


    public static ulong FromTicks(long ticksSince1900)
    {
        var seconds = (ulong)(ticksSince1900 / TimeSpan.TicksPerSecond);
        var remainder = (ulong)(ticksSince1900 % TimeSpan.TicksPerSecond);
        var fraction = (remainder << 32) / (ulong)TimeSpan.TicksPerSecond;
        return (seconds << 32) | fraction;
    }


    public static TimeSpan ToTimeSpan(ulong ntp)
    {
        var seconds = (long)(ntp >> 32);
        var fraction = (long)(ntp & 0xFFFFFFFF);
        return TimeSpan.FromTicks(seconds * TimeSpan.TicksPerSecond + (fraction * TimeSpan.TicksPerSecond >> 32));
    }


    public static void Write(Span<byte> destination, ulong ntp) => BinaryPrimitives.WriteUInt64BigEndian(destination, ntp);
}
