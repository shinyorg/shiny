using System;

namespace Shiny.Locations;


/// <summary>
/// Describes how the GPS listener should behave when the app is not in the foreground.
/// </summary>
public enum GpsBackgroundMode
{
    /// <summary>
    /// The GPS listener runs only while the app is in the foreground.
    /// </summary>
    None,

    /// <summary>
    /// Low-power background tracking. iOS uses significant location changes; Android delivers roughly three to four updates per hour.
    /// </summary>
    Standard,

    /// <summary>
    /// Continuous, high-frequency background tracking. iOS uses full background updates and Android runs a foreground service, both delivering updates approximately every second.
    /// </summary>
    Realtime
}

/// <summary>
/// Configuration for starting a GPS listener, including background behavior and accuracy preferences.
/// </summary>
/// <param name="BackgroundMode">How the listener should behave when the app is backgrounded.</param>
/// <param name="RequestPreciseAccuracy">Whether to request high-precision location instead of an approximate one.</param>
/// <param name="AutoRestart">Whether the listener should automatically restart after the app is force-quit and relaunched by the OS.</param>
public record GpsRequest(
    GpsBackgroundMode BackgroundMode = GpsBackgroundMode.None,
    bool RequestPreciseAccuracy = false,
    bool AutoRestart = true
)
{
    /// <summary>
    /// Lets the OS hold readings back and hand them over in batches, up to this long after the first one was
    /// taken, so the device can stay asleep between deliveries (low-power trip logging). Every reading is still
    /// delivered to <see cref="IGpsDelegate.OnReading"/>, one at a time, in the order it was taken - only later.
    /// <c>null</c> (the default) delivers each reading as soon as it arrives.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Android only.</b> Google Play services' fused provider batches through
    /// <c>LocationRequest.Builder.setMaxUpdateDelayMillis</c>; without Google Play services the platform
    /// <c>LocationManager</c> batches on Android 12 (API 31) and later. Batching only happens when the delay is
    /// at least twice the request's interval, and some devices have no batching hardware, in which case
    /// readings arrive as usual.
    /// </para>
    /// <para>
    /// iOS, Mac Catalyst, macOS, Windows, Linux and the browser have no batching API (Apple's deferred-updates
    /// API was removed), so the value is ignored there and readings are delivered as they arrive.
    /// </para>
    /// </remarks>
    public TimeSpan? MaxBatchDelay { get; init; }


    /// <summary>
    /// A foreground-only GPS request with default accuracy.
    /// </summary>
    public static GpsRequest Foreground => new(GpsBackgroundMode.None, false);

    /// <summary>
    /// A low-power background GPS request with default accuracy.
    /// </summary>
    public static GpsRequest Background => new(GpsBackgroundMode.Standard, false);

    /// <summary>
    /// A high-frequency real-time background GPS request.
    /// </summary>
    /// <param name="requestPreciseAccuracy">Whether to request high-precision location.</param>
    public static GpsRequest Realtime(bool requestPreciseAccuracy) => new(GpsBackgroundMode.Realtime, requestPreciseAccuracy);
}
