using System.Linq;
using Shiny.Beacons.Infrastructure;
using Shiny.BluetoothLE;

namespace Shiny.Beacons;


/// <summary>
/// Turns scan results into Eddystone frames with filtered distances. One instance per subscription; not thread
/// safe (a scan delivers serially).
/// </summary>
internal sealed class EddystoneConverter(BeaconRangingOptions options)
{
    // see IBeaconConverter - the filter dictionary needs sweeping on a long-running scan
    const int PruneEvery = 500;

    readonly BeaconRangingOptions options = options;
    readonly RssiFilterSet filters = new(options);
    int sinceLastPrune;


    public void Clear() => this.filters.Clear();


    public EddystoneFrame? Convert(ScanResult result)
    {
        var serviceData = result.AdvertisementData?.ServiceData;
        if (serviceData == null || serviceData.Length == 0)
            return null;

        var eddystone = serviceData.FirstOrDefault(x => EddystoneParser.IsEddystoneServiceUuid(x.Uuid));
        if (eddystone?.Data == null || eddystone.Data.Length == 0)
            return null;

        var peripheralId = result.Peripheral.Uuid;
        var filtered = this.filters.Add(peripheralId, result.Rssi);

        if (++this.sinceLastPrune >= PruneEvery)
        {
            this.sinceLastPrune = 0;
            this.filters.PruneIdle();
        }

        return EddystoneParser.Parse(eddystone.Data, peripheralId, result.Rssi, this.options, filtered);
    }
}
