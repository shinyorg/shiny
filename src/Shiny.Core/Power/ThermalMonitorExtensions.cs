using Shiny.Power;

namespace Shiny;


public static class ThermalMonitorExtensions
{
    /// <summary>
    /// Returns true when the device is hot enough that the system is throttling it
    /// (<see cref="ThermalState.Serious"/> or <see cref="ThermalState.Critical"/>) - the point at which optional work
    /// should be postponed. <see cref="ThermalState.Unknown"/> is never throttled.
    /// </summary>
    public static bool IsThrottled(this IThermalMonitor monitor) => monitor.State.IsThrottled();


    /// <summary>
    /// Returns true for <see cref="ThermalState.Serious"/> and <see cref="ThermalState.Critical"/>.
    /// </summary>
    public static bool IsThrottled(this ThermalState state)
        => state == ThermalState.Serious || state == ThermalState.Critical;
}
