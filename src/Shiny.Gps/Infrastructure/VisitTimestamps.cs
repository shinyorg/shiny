using System;

namespace Shiny.Locations.Infrastructure;


/// <summary>
/// Maps CoreLocation visit times to <see cref="DateTimeOffset"/>. <c>CLVisit</c> uses
/// <c>NSDate.distantPast</c> (year 1) for an arrival it never saw and <c>NSDate.distantFuture</c> (year 4001)
/// for a visit still in progress; both become null.
/// </summary>
internal static class VisitTimestamps
{
    // anything outside 1970 - 3000 is one of the sentinels (or garbage), never a real visit
    const double MinSeconds = 0;
    const double MaxSeconds = 32_503_680_000; // 3000-01-01T00:00:00Z


    public static DateTimeOffset? FromSecondsSince1970(double seconds)
    {
        DateTimeOffset? result = null;
        if (Double.IsFinite(seconds) && seconds > MinSeconds && seconds < MaxSeconds)
            result = DateTimeOffset.UnixEpoch.AddSeconds(seconds);

        return result;
    }
}
