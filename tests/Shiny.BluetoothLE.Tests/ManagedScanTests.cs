using Shiny.BluetoothLE.Managed;

namespace Shiny.BluetoothLE.Tests;


public class ManagedScanTests
{
    [Fact]
    public async Task Stop_StopsTheScan_AndItCanStartAgain()
    {
        var ble = new FakeBleManager();
        using var scan = new ManagedScan(ble);

        await scan.Start();
        Assert.Equal(1, ble.ActiveScans);

        // the subscription used to be discarded - Stop left the native scan running
        scan.Stop();
        Assert.Equal(0, ble.ActiveScans);

        // and the next Start failed with "There is already an existing scan"
        await scan.Start();
        Assert.Equal(1, ble.ActiveScans);
        Assert.Equal(2, ble.Subscriptions);
    }


    [Fact]
    public async Task Dispose_StopsTheScan()
    {
        var ble = new FakeBleManager();
        var scan = new ManagedScan(ble);

        await scan.Start();
        scan.Dispose();

        Assert.Equal(0, ble.ActiveScans);
    }
}
