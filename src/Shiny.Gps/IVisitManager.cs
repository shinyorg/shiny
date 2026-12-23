using System.Threading.Tasks;

namespace Shiny.Locations;


/// <summary>
/// Monitors visits - places the user stays at for a while (home, work, a café) - and reports the arrival and
/// the departure of each to every registered <see cref="IVisitDelegate"/>, including while the app is in the
/// background or has been terminated.
/// </summary>
/// <remarks>
/// <para>
/// iOS, Mac Catalyst and macOS use CoreLocation's visit monitoring (<c>startMonitoringVisits</c>), the most
/// power-efficient location service Apple offers. The OS decides when a stay counts as a visit and may report
/// it minutes late; <see cref="VisitOptions"/> has no effect there.
/// </para>
/// <para>
/// Android has no visit API, so Shiny detects them itself from a low-power, batched location stream: a visit
/// starts once readings stay within <see cref="VisitOptions.DwellRadiusMeters"/> for
/// <see cref="VisitOptions.DwellTime"/>, and ends once a reading is clearly outside that radius.
/// </para>
/// <para>
/// Every other platform reports <see cref="AccessState.NotSupported"/>.
/// </para>
/// </remarks>
public interface IVisitManager
{
    /// <summary>
    /// Whether visit monitoring is running. It stays on across app restarts and relaunches until
    /// <see cref="Stop"/> is called.
    /// </summary>
    bool IsStarted { get; }

    /// <summary>
    /// Requests the location permissions visit monitoring needs: "always" (background) location on iOS, and
    /// fine plus background location on Android.
    /// </summary>
    /// <returns>
    /// <see cref="AccessState.Available"/> when visits can be monitored in the background,
    /// <see cref="AccessState.Restricted"/> when only foreground (or, on Android, only approximate) location was
    /// granted, and <see cref="AccessState.NotSupported"/> on platforms without visit monitoring.
    /// </returns>
    Task<AccessState> RequestAccess();

    /// <summary>
    /// Starts monitoring visits. Does nothing if monitoring is already running.
    /// </summary>
    /// <exception cref="System.InvalidOperationException">Location access is not available.</exception>
    /// <exception cref="System.PlatformNotSupportedException">The platform has no visit monitoring.</exception>
    Task Start();

    /// <summary>
    /// Stops monitoring visits. A visit in progress gets no departure.
    /// </summary>
    Task Stop();
}
