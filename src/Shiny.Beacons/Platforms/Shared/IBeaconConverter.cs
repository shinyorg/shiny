using Shiny.Beacons.Infrastructure;
using Shiny.BluetoothLE;

namespace Shiny.Beacons;


/// <summary>
/// Turns scan results into iBeacon observations with filtered distances - shared by <see cref="BleBeaconScanner"/>
/// and <see cref="BeaconScanFeed"/>. One instance per scan or subscription; not thread safe (a scan delivers serially).
/// </summary>
internal sealed class IBeaconConverter(BeaconRangingOptions options)
{
    // A monitoring scan can run for days in a busy environment, and every distinct beacon identity
    // it has ever heard owns a filter. The samples inside each one age out on their own, but the
    // dictionary itself does not - so empty filters are swept periodically rather than never.
    const int PruneEvery = 500;

    readonly BeaconRangingOptions options = options;
    readonly RssiFilterSet filters = new(options);
    int sinceLastPrune;


    public void Clear() => this.filters.Clear();


    public Beacon? Convert(ScanResult result)
    {
        var manufacturerData = result.AdvertisementData?.ManufacturerData;
        if (manufacturerData?.Data == null)
            return null;

        var isBeacon = this.options.AllowNonAppleCompanyId
            ? IBeaconPacket.IsIBeacon(manufacturerData.Data)
            : IBeaconPacket.IsIBeacon(manufacturerData.CompanyId, manufacturerData.Data);

        if (!isBeacon)
            return null;

        var parsed = IBeaconPacket.Read(manufacturerData.Data);
        if (parsed == null)
            return null;

        var (uuid, major, minor, advertisedTxPower) = parsed.Value;
        var identity = new BeaconIdentity(uuid, major, minor);

        // a beacon that calibrates itself at 0 dBm is not calibrated at all
        var txPower = advertisedTxPower == 0 ? this.options.DefaultTxPower : advertisedTxPower;

        var filtered = this.filters.Add(identity.ToString(), result.Rssi);
        var distance = this.options.DistanceEstimator.Estimate(filtered, txPower);

        if (++this.sinceLastPrune >= PruneEvery)
        {
            this.sinceLastPrune = 0;
            this.filters.PruneIdle();
        }

        return new Beacon(
            uuid,
            major,
            minor,
            result.Rssi,
            this.options.ToProximity(distance),
            distance,
            advertisedTxPower,
            this.options.TimeProvider.GetUtcNow()
        );
    }
}
