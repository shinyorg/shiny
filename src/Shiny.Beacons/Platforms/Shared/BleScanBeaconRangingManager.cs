using System;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Threading.Tasks;
using Shiny.BluetoothLE;

namespace Shiny.Beacons;


/// <summary>
/// Ranges iBeacons by scanning for their advertisements directly.
/// </summary>
/// <remarks>
/// Used on Android, Windows, Linux and any other host where BLE manufacturer data reaches the app.
/// Apple platforms register the CoreLocation implementation instead.
/// </remarks>
public class BleScanBeaconRangingManager : IBeaconRangingManager
{
    readonly IBleManager bleManager;
    readonly BeaconRangingOptions options;
#if ANDROID
    readonly AndroidPlatform? platform;
#endif


    /// <summary>
    /// Creates the manager.
    /// </summary>
    /// <param name="bleManager">The BLE central used to scan.</param>
    /// <param name="options">Filtering, distance and threshold settings.</param>
    public BleScanBeaconRangingManager(IBleManager bleManager, BeaconRangingOptions options)
    {
        this.bleManager = bleManager;
        this.options = options;
    }


    /// <inheritdoc />
    public AccessState CurrentStatus => this.bleManager.CurrentAccess;

#if ANDROID
    /// <summary>
    /// Creates the manager - with the platform, so fine location is requested on Android 12+ when the app declares it.
    /// </summary>
    public BleScanBeaconRangingManager(IBleManager bleManager, BeaconRangingOptions options, AndroidPlatform platform)
        : this(bleManager, options)
        => this.platform = platform;
#endif


    /// <inheritdoc />
    public async Task<AccessState> RequestAccess()
    {
        var access = await this.bleManager.RequestAccess().ToTask().ConfigureAwait(false);
#if ANDROID
        if (this.platform != null)
            access = await AndroidBeaconAccess.RequestLocationIfDeclared(this.platform, access).ConfigureAwait(false);
#endif
        return access;
    }

    /// <inheritdoc />
    public IObservable<Beacon> WhenBeaconRanged(BeaconRegion region)
        => Observable
            .FromAsync(this.RequestAccess)
            .Do(access => access.Assert())
            // the scan is shared with monitoring - the platforms allow only one at a time
            .SelectMany(_ => BeaconScanFeed
                .For(this.bleManager, this.options)
                .WhenBeaconSeen(false)
                .Where(region.IsBeaconInRegion)
            );
}
