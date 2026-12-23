using System;

namespace Shiny.Power;


/// <summary>
/// Reports how hot the device is running, so an app can back off optional work while the system is throttling.
/// Register it with <c>services.AddThermalMonitor()</c>.
/// </summary>
/// <remarks>
/// Apple platforms read <c>NSProcessInfo.thermalState</c>, Android 10+ (API 29) <c>PowerManager.currentThermalStatus</c>.
/// Everywhere else (Windows, Linux, Blazor WebAssembly, Android before API 29) <see cref="State"/> is
/// <see cref="ThermalState.Unknown"/> and <see cref="Changed"/> never fires.
/// </remarks>
public interface IThermalMonitor
{
    /// <summary>
    /// Fires when <see cref="State"/> changes. The platform listener only runs while something is subscribed.
    /// </summary>
    event EventHandler? Changed;

    /// <summary>
    /// Gets the current thermal state of the device.
    /// </summary>
    ThermalState State { get; }
}
