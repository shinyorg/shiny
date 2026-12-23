namespace Shiny.Power;

/// <summary>
/// How hot the device is running, in the four levels Apple's <c>NSProcessInfo.thermalState</c> uses. Android's
/// seven thermal statuses are folded into the same four.
/// </summary>
public enum ThermalState
{
    /// <summary>
    /// The platform does not report a thermal state (Windows, Linux, the browser, Android before API 29)
    /// </summary>
    Unknown,

    /// <summary>
    /// Within normal limits - no action needed (Android <c>THERMAL_STATUS_NONE</c>)
    /// </summary>
    Nominal,

    /// <summary>
    /// Slightly elevated - the system may start to throttle background work; defer what can wait
    /// (Android <c>THERMAL_STATUS_LIGHT</c>)
    /// </summary>
    Fair,

    /// <summary>
    /// High - performance is being throttled; cut CPU, GPU and network use, postpone optional work
    /// (Android <c>THERMAL_STATUS_MODERATE</c> / <c>THERMAL_STATUS_SEVERE</c>)
    /// </summary>
    Serious,

    /// <summary>
    /// Significantly impacting the device - stop everything that isn't essential
    /// (Android <c>THERMAL_STATUS_CRITICAL</c>, <c>EMERGENCY</c> and <c>SHUTDOWN</c>)
    /// </summary>
    Critical
}
