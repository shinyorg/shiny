using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using Shiny.BluetoothLE;

namespace Shiny.TrimTests;


static class BleTests
{
    public static TrimTest[] All =>
    [
        new("BLE: an advertisement scan result arrives with its data", AdvertisementScan),
        new("BLE: a chooser pick connects and lists characteristics", ChooserAndCharacteristics),
        new("BLE: an advertisement without a TX power reports none", AdvertisementWithoutTxPower),
        new("BLE: StopScan stops the browser scan", StopScanStopsTheBrowserScan),
        new("BLE: two notify subscribers share one browser subscription", SharedNotifications),
        new("BLE: a notify subscription kept across a reconnect resubscribes", NotificationsAfterReconnect),
        new("BLE: GetService and GetDescriptor accept short UUIDs", ShortUuidLookups),
        new("BLE: GetScanSupport reads what the browser offers", ScanSupport),
        new("BLE: GetCharacteristic reads one characteristic", SingleCharacteristic),
        new("BLE: a characteristic is read and written", ReadWriteCharacteristic),
        new("BLE: GetPermittedPeripherals restores a granted peripheral", PermittedPeripherals),
        new("BLE: a filtered chooser scan sends its UUIDs as one array", ChooserFilterArgument)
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


    // only the array call, so the single GetCharacteristic can't keep JsCharacteristic alive for it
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


    // ble.js sends hasTxPower: false (and txPower 0) when the advertisement carries none - Web Bluetooth's null
    // could not be read into the int field - and 0 dBm with hasTxPower: true is a real TX power
    static async Task AdvertisementWithoutTxPower()
    {
        var js = new FakeJSRuntime()
            .HandleImport()
            .Handle("scanSupport", """{"advertisements":true,"chooser":true}""")
            .Handle("startScan", (string?)null)
            .Handle("stopScan", (string?)null);

        var manager = new BrowserBleManager(js);
        var results = new List<ScanResult>();
        var two = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using (manager.Scan().Subscribe(x =>
        {
            lock (results)
            {
                results.Add(x);
                if (results.Count == 2)
                    two.TrySetResult();
            }
        }))
        {
            var dotNet = await WaitForDotNetRef(js, "startScan");
            await js.InvokeDotNet(dotNet, "OnScan", """[{"deviceId":"dev-1","deviceName":"A","txPower":0,"hasTxPower":false,"rssi":-60}]""");
            await js.InvokeDotNet(dotNet, "OnScan", """[{"deviceId":"dev-2","deviceName":"B","txPower":0,"hasTxPower":true,"rssi":-61}]""");
            await two.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(true, results[0].AdvertisementData?.TxPower == null, "absent tx power is null");
            Assert.Equal(0, results[1].AdvertisementData?.TxPower ?? -1, "0 dBm tx power");
        }

        await manager.DisposeAsync();
    }


    static async Task StopScanStopsTheBrowserScan()
    {
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var js = new FakeJSRuntime()
            .HandleImport()
            .Handle("scanSupport", """{"advertisements":true,"chooser":true}""")
            .Handle("startScan", (string?)null)
            .Handle("stopScan", _ =>
            {
                stopped.TrySetResult();
                return null;
            });

        var manager = new BrowserBleManager(js);
        using var sub = manager.Scan().Subscribe(_ => { });
        await WaitForDotNetRef(js, "startScan");

        // StopScan used to clear IsScanning and nothing else - the browser kept scanning
        manager.StopScan();
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(false, manager.IsScanning, "IsScanning");

        await manager.DisposeAsync();
    }


    static async Task SharedNotifications()
    {
        var starts = 0;
        var stops = 0;
        var js = new FakeJSRuntime()
            .HandleImport()
            .Handle("scanSupport", """{"advertisements":false,"chooser":true}""")
            .Handle("requestDevice", Advertisement)
            .Handle("connect", (string?)null)
            .Handle("disconnect", (string?)null)
            .Handle("startNotifications", _ =>
            {
                Interlocked.Increment(ref starts);
                return null;
            })
            .Handle("stopNotifications", _ =>
            {
                Interlocked.Increment(ref stops);
                return null;
            });

        var manager = new BrowserBleManager(js);
        var scan = await manager.Scan().FirstAsync().ToTask().WaitAsync(TimeSpan.FromSeconds(5));
        var peripheral = scan.Peripheral;
        peripheral.Connect(null);
        await peripheral.WhenStatusChanged().Where(x => x == ConnectionState.Connected).FirstAsync().ToTask().WaitAsync(TimeSpan.FromSeconds(5));

        var first = new List<byte[]>();
        var second = new List<byte[]>();
        var firstSub = peripheral.NotifyCharacteristic("180D", "2A37").Subscribe(x => { lock (first) first.Add(x.Data!); });
        // the short and full spellings are one characteristic - ble.js keys them the same way
        var secondSub = peripheral.NotifyCharacteristic("0000180d-0000-1000-8000-00805f9b34fb", "2a37").Subscribe(x => { lock (second) second.Add(x.Data!); });

        for (var i = 0; i < 100 && Volatile.Read(ref starts) == 0; i++)
            await Task.Delay(20);
        await Task.Delay(100);
        Assert.Equal(1, Volatile.Read(ref starts), "startNotifications calls");

        var dotNet = js.DotNetObjectIdPassedTo("startNotifications");
        await js.InvokeDotNet(dotNet, "OnNotification", """["180D","2A37","AEg="]""");
        Assert.Equal(1, first.Count, "first subscriber notifications");
        Assert.Equal(1, second.Count, "second subscriber notifications");

        // the first to leave used to stop notifications for the other
        firstSub.Dispose();
        await Task.Delay(100);
        Assert.Equal(0, Volatile.Read(ref stops), "stopNotifications while a subscriber remains");

        await js.InvokeDotNet(dotNet, "OnNotification", """["180D","2A37","AEk="]""");
        Assert.Equal(2, second.Count, "remaining subscriber still notified");

        secondSub.Dispose();
        for (var i = 0; i < 100 && Volatile.Read(ref stops) == 0; i++)
            await Task.Delay(20);
        Assert.Equal(1, Volatile.Read(ref stops), "stopNotifications once the last subscriber leaves");

        await manager.DisposeAsync();
    }


    static async Task NotificationsAfterReconnect()
    {
        var starts = 0;
        var js = new FakeJSRuntime()
            .HandleImport()
            .Handle("scanSupport", """{"advertisements":false,"chooser":true}""")
            .Handle("requestDevice", Advertisement)
            .Handle("connect", (string?)null)
            .Handle("disconnect", (string?)null)
            .Handle("startNotifications", _ =>
            {
                Interlocked.Increment(ref starts);
                return null;
            })
            .Handle("stopNotifications", (string?)null);

        var manager = new BrowserBleManager(js);
        var scan = await manager.Scan().FirstAsync().ToTask().WaitAsync(TimeSpan.FromSeconds(5));
        var peripheral = scan.Peripheral;
        peripheral.Connect(null);
        await peripheral.WhenStatusChanged().Where(x => x == ConnectionState.Connected).FirstAsync().ToTask().WaitAsync(TimeSpan.FromSeconds(5));

        var received = new List<byte[]>();
        var kept = peripheral.NotifyCharacteristic("180D", "2A37").Subscribe(x => { lock (received) received.Add(x.Data!); });
        for (var i = 0; i < 100 && Volatile.Read(ref starts) == 0; i++)
            await Task.Delay(20);
        Assert.Equal(1, Volatile.Read(ref starts), "startNotifications on the first connection");

        // the link drops (gattserverdisconnected) and comes back
        var dotNet = js.DotNetObjectIdPassedTo("connect");
        await js.InvokeDotNet(dotNet, "OnConnectionStateChanged", "[false]");
        Assert.Equal(ConnectionState.Disconnected, peripheral.Status, "status after the drop");

        peripheral.Connect(null);
        await peripheral.WhenStatusChanged().Where(x => x == ConnectionState.Connected).FirstAsync().ToTask().WaitAsync(TimeSpan.FromSeconds(5));

        // a subscriber joining now used to share the dead subscription, and startNotifications never ran again
        var joined = new List<byte[]>();
        var late = peripheral.NotifyCharacteristic("180D", "2A37").Subscribe(x => { lock (joined) joined.Add(x.Data!); });
        for (var i = 0; i < 100 && Volatile.Read(ref starts) < 2; i++)
            await Task.Delay(20);
        await Task.Delay(100);
        Assert.Equal(2, Volatile.Read(ref starts), "startNotifications on the new connection");

        await js.InvokeDotNet(dotNet, "OnNotification", """["180D","2A37","AEg="]""");
        Assert.Equal(1, received.Count, "kept subscriber notified");
        Assert.Equal(1, joined.Count, "late subscriber notified");

        kept.Dispose();
        late.Dispose();
        await manager.DisposeAsync();
    }


    static async Task ShortUuidLookups()
    {
        var js = new FakeJSRuntime()
            .HandleImport()
            .Handle("scanSupport", """{"advertisements":false,"chooser":true}""")
            .Handle("requestDevice", Advertisement)
            .Handle("connect", (string?)null)
            .Handle("disconnect", (string?)null)
            .Handle("getServices", """["0000180d-0000-1000-8000-00805f9b34fb"]""")
            .Handle("getDescriptors", """["00002902-0000-1000-8000-00805f9b34fb"]""");

        var manager = new BrowserBleManager(js);
        var scan = await manager.Scan().FirstAsync().ToTask().WaitAsync(TimeSpan.FromSeconds(5));
        var peripheral = scan.Peripheral;
        peripheral.Connect(null);
        await peripheral.WhenStatusChanged().Where(x => x == ConnectionState.Connected).FirstAsync().ToTask().WaitAsync(TimeSpan.FromSeconds(5));

        var service = await peripheral.GetService("180D").ToTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("0000180d-0000-1000-8000-00805f9b34fb", service.Uuid, "service uuid");

        var descriptor = await peripheral.GetDescriptor("180D", "2A37", "2902").ToTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("00002902-0000-1000-8000-00805f9b34fb", descriptor.Uuid, "descriptor uuid");

        await manager.DisposeAsync();
    }


    static async Task ScanSupport()
    {
        var js = new FakeJSRuntime()
            .HandleImport()
            .Handle("scanSupport", """{"advertisements":false,"chooser":true}""");

        var manager = new BrowserBleManager(js);
        var support = await manager.GetScanSupport().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(false, support.Advertisements, "advertisements");
        Assert.Equal(true, support.Chooser, "chooser");

        await manager.DisposeAsync();
    }


    static async Task SingleCharacteristic()
    {
        var js = new FakeJSRuntime()
            .HandleImport()
            .Handle("scanSupport", """{"advertisements":false,"chooser":true}""")
            .Handle("requestDevice", Advertisement)
            .Handle("connect", (string?)null)
            .Handle("disconnect", (string?)null)
            .Handle("getCharacteristic", """{"uuid":"00002a5b-0000-1000-8000-00805f9b34fb","properties":16}""");

        var manager = new BrowserBleManager(js);
        var peripheral = await ConnectChosen(manager);

        var characteristic = await peripheral.GetCharacteristic("1816", "2A5B").ToTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("00002a5b-0000-1000-8000-00805f9b34fb", characteristic.Uuid, "characteristic uuid");
        Assert.Equal(CharacteristicProperties.Notify, characteristic.Properties, "properties");

        await manager.DisposeAsync();
    }


    static async Task ReadWriteCharacteristic()
    {
        var js = new FakeJSRuntime()
            .HandleImport()
            .Handle("scanSupport", """{"advertisements":false,"chooser":true}""")
            .Handle("requestDevice", Advertisement)
            .Handle("connect", (string?)null)
            .Handle("disconnect", (string?)null)
            .Handle("readCharacteristic", "\"AQID\"")
            .Handle("writeCharacteristic", (string?)null);

        var manager = new BrowserBleManager(js);
        var peripheral = await ConnectChosen(manager);

        var read = await peripheral.ReadCharacteristic("180F", "2A19").ToTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("1,2,3", String.Join(",", read.Data ?? []), "read bytes");

        // byte[] crosses out of band, through JSInterop's own converter
        await peripheral.WriteCharacteristic("180F", "2A19", [9, 8]).ToTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(js.SentByteArrays.Any(x => x.SequenceEqual(new byte[] { 9, 8 })), "written bytes sent to JS");

        await manager.DisposeAsync();
    }


    static async Task PermittedPeripherals()
    {
        var js = new FakeJSRuntime()
            .HandleImport()
            .Handle("getDevices", """[{"deviceId":"dev-9","deviceName":"Cadence"}]""")
            .Handle("connect", (string?)null)
            .Handle("disconnect", (string?)null);

        var manager = new BrowserBleManager(js);
        var permitted = await manager.GetPermittedPeripherals().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, permitted.Count, "permitted peripherals");
        Assert.Equal("Cadence", permitted[0].Name, "name");

        // a saved id finds it again, and it connects without a chooser
        var known = Assert.NotNull(manager.GetKnownPeripheral("DEV-9"), "known peripheral");
        known.Connect(null);
        await known.WhenStatusChanged().Where(x => x == ConnectionState.Connected).FirstAsync().ToTask().WaitAsync(TimeSpan.FromSeconds(5));

        await manager.DisposeAsync();
    }


    // ble.js's requestDevice(serviceUuids) takes one array; the string[] used to be spread into the argument list
    static async Task ChooserFilterArgument()
    {
        var js = new FakeJSRuntime()
            .HandleImport()
            .Handle("scanSupport", """{"advertisements":false,"chooser":true}""")
            .Handle("requestDevice", "null");

        var manager = new BrowserBleManager(js);
        await manager.Scan(new ScanConfig("1816", "180F")).ToList().ToTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("""[["1816","180F"]]""", js.ArgsOf("requestDevice"), "requestDevice arguments");

        await manager.DisposeAsync();
    }


    static async Task<IPeripheral> ConnectChosen(BrowserBleManager manager)
    {
        var scan = await manager.Scan().FirstAsync().ToTask().WaitAsync(TimeSpan.FromSeconds(5));
        var peripheral = scan.Peripheral;
        peripheral.Connect(null);
        await peripheral.WhenStatusChanged().Where(x => x == ConnectionState.Connected).FirstAsync().ToTask().WaitAsync(TimeSpan.FromSeconds(5));
        return peripheral;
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
