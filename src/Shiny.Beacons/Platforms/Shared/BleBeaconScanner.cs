using System;
using System.Reactive.Linq;
using Shiny.Beacons.Infrastructure;
using Shiny.BluetoothLE;

namespace Shiny.Beacons;


/// <summary>
/// Turns a raw BLE scan into a stream of iBeacon observations with filtered distances.
/// </summary>
/// <remarks>
/// <para>
/// This is the engine behind ranging and monitoring on every platform except Apple's. iBeacon is
/// manufacturer data under Apple's company identifier, which Android, Windows, BlueZ and Web
/// Bluetooth all hand over untouched - only CoreBluetooth strips it, which is why Apple platforms
/// go through CoreLocation instead.
/// </para>
/// <para>
/// The scan is shared: one underlying <see cref="IBleManager.Scan"/> subscription feeds every
/// caller, because the platforms allow only one scan at a time.
/// </para>
/// </remarks>
public class BleBeaconScanner
{
    readonly IBleManager bleManager;
    readonly IBeaconConverter converter;
    readonly IObservable<Beacon> scanner;


    /// <summary>
    /// Creates a scanner.
    /// </summary>
    /// <param name="bleManager">The BLE central used to scan.</param>
    /// <param name="options">Filtering, distance and threshold settings.</param>
    /// <param name="scanConfig">
    /// Platform scan options. Android passes an <c>AndroidScanConfig</c> here to select a scan mode.
    /// </param>
    public BleBeaconScanner(IBleManager bleManager, BeaconRangingOptions options, ScanConfig? scanConfig = null)
    {
        this.bleManager = bleManager;
        this.converter = new IBeaconConverter(options);

        this.scanner = this.bleManager
            .Scan(scanConfig)
            .Select(this.converter.Convert)
            .Where(x => x != null)
            .Select(x => x!)
            .Finally(this.converter.Clear)
            .Publish()
            .RefCount();
    }


    /// <summary>
    /// Every iBeacon observation seen while subscribed.
    /// </summary>
    public IObservable<Beacon> WhenBeaconSeen() => this.scanner;


    /// <summary>
    /// Only the observations belonging to a region.
    /// </summary>
    /// <param name="region">The region to filter to.</param>
    public IObservable<Beacon> WhenBeaconSeen(BeaconRegion region)
        => this.scanner.Where(region.IsBeaconInRegion);
}
