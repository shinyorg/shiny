using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using Shiny.BluetoothLE;

namespace Shiny.TrimTests;


static class BleTests
{
    public static TrimTest[] All =>
    [
        new("BLE: an advertisement scan result arrives with its data", AdvertisementScan),
        new("BLE: a chooser pick connects and lists characteristics", ChooserAndCharacteristics)
    ];


    // the payload is what wwwroot/ble.js sends from its advertisementreceived handler
    const string Advertisement = """
        {"deviceId":"dev-1","deviceName":"Thermometer","txPower":-59,"rssi":-60,"uuids":["0000180f-0000-1000-8000-00805f9b34fb"],
         "manufacturerData":[{"companyId":76,"data":"AhUBAgM="}],
         "serviceData":[{"uuid":"0000feaa-0000-1000-8000-00805f9b34fb","data":"EAA="}]}
        """;


    static async Task AdvertisementScan()
    {
        var js = new FakeJSRuntime()
            .HandleImport()
            .Handle("scanSupport", """{"advertisements":true,"chooser":true}""")
            .Handle("startScan", (string?)null)
            .Handle("stopScan", (string?)null);

        var manager = new BrowserBleManager(js);
        var result = new TaskCompletionSource<ScanResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        using (manager.Scan().Subscribe(x => result.TrySetResult(x), ex => result.TrySetException(ex)))
        {
            var dotNet = await WaitForDotNetRef(js, "startScan");
            await js.InvokeDotNet(dotNet, "OnScan", $"[{Advertisement}]");

            var scan = await result.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(-60, scan.Rssi, "rssi");
            Assert.Equal("Thermometer", scan.Peripheral.Name, "name");

            var manufacturer = Assert.NotNull(scan.AdvertisementData?.ManufacturerData, "manufacturer data");
            Assert.Equal((ushort)76, manufacturer.CompanyId, "company id");
            Assert.Equal(1, scan.AdvertisementData?.ServiceData?.Length ?? 0, "service data entries");
        }

        await manager.DisposeAsync();
    }


    // only the array call: GetCharacteristic (single) would keep JsCharacteristic alive through InvokeAsync<T>
    static async Task ChooserAndCharacteristics()
    {
        var js = new FakeJSRuntime()
            .HandleImport()
            .Handle("scanSupport", """{"advertisements":false,"chooser":true}""")
            .Handle("requestDevice", Advertisement)
            .Handle("connect", (string?)null)
            .Handle("disconnect", (string?)null)
            .Handle("getCharacteristics", """[{"uuid":"00002a19-0000-1000-8000-00805f9b34fb","properties":18}]""");

        var manager = new BrowserBleManager(js);
        var scan = await manager.Scan().FirstAsync().ToTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal((ushort)76, scan.AdvertisementData?.ManufacturerData?.CompanyId ?? 0, "chooser manufacturer data");

        var peripheral = scan.Peripheral;
        peripheral.Connect(null);
        await peripheral.WhenStatusChanged().Where(x => x == ConnectionState.Connected).FirstAsync().ToTask().WaitAsync(TimeSpan.FromSeconds(5));

        var characteristics = await peripheral.GetCharacteristics("0000180f-0000-1000-8000-00805f9b34fb").ToTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, characteristics.Count, "characteristics");
        Assert.Equal("00002a19-0000-1000-8000-00805f9b34fb", characteristics[0].Uuid, "characteristic uuid");

        await manager.DisposeAsync();
    }


    // Scan() calls startScan on the thread pool, so the reference shows up a moment after subscribing
    static async Task<long> WaitForDotNetRef(FakeJSRuntime js, string identifier)
    {
        for (var i = 0; i < 100; i++)
        {
            try
            {
                return js.DotNetObjectIdPassedTo(identifier);
            }
            catch (InvalidOperationException)
            {
                await Task.Delay(50);
            }
        }
        return js.DotNetObjectIdPassedTo(identifier);
    }
}
