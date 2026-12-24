using System;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Threading.Tasks;
using Shiny.BluetoothLE;

namespace Shiny.Beacons;


/// <summary>
/// Scans for Eddystone frames on every platform, Apple included.
/// </summary>
/// <remarks>
/// Eddystone is service data under UUID 0xFEAA rather than manufacturer data, so CoreBluetooth
/// passes it through untouched - unlike iBeacon. On its own the scan filters on that service UUID, which also
/// happens to be what iOS requires before it will deliver scan results to a backgrounded app; while iBeacon
/// ranging or monitoring shares the scan it is widened to cover both.
/// </remarks>
public class BleEddystoneScanner : IEddystoneScanner
{
    readonly IBleManager bleManager;
    readonly BeaconRangingOptions options;


    /// <summary>
    /// Creates the scanner.
    /// </summary>
    /// <param name="bleManager">The BLE central used to scan.</param>
    /// <param name="options">Filtering, distance and threshold settings.</param>
    public BleEddystoneScanner(IBleManager bleManager, BeaconRangingOptions options)
    {
        this.bleManager = bleManager;
        this.options = options;
    }


    /// <inheritdoc />
    public AccessState CurrentStatus => this.bleManager.CurrentAccess;

    /// <inheritdoc />
    public Task<AccessState> RequestAccess() => this.bleManager.RequestAccess().ToTask();


    /// <inheritdoc />
    /// <remarks>
    /// Shares one scan with BLE-scan iBeacon ranging and monitoring (Android and Linux allow only one scan at a
    /// time). A scan error ends every current subscription; a later subscription starts a new scan.
    /// </remarks>
    public IObservable<EddystoneFrame> WhenFrameReceived()
        => Observable
            .FromAsync(this.RequestAccess)
            .Do(access => access.Assert())
            .SelectMany(_ => BeaconScanFeed.For(this.bleManager, this.options).WhenEddystoneFrame());
}
