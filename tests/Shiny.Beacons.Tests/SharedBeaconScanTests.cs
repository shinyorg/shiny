using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shiny.Beacons.Tests.Fakes;
using Shiny.BluetoothLE;

namespace Shiny.Beacons.Tests;


/// <summary>
/// BLE-scan ranging and monitoring share one scan - Android and Linux allow only one at a time, so ranging used to
/// throw while monitoring ran, and monitoring failed (and retried) for as long as ranging lasted.
/// </summary>
public class SharedBeaconScanTests
{
    static readonly Guid Uuid = new("E2C56DB5-DFFB-48D2-B060-D0F5A71096E0");

    readonly FakeTimeProvider clock = new(DateTimeOffset.Parse("2026-11-26T12:00:00Z"));
    readonly SingleScanBleManager ble = new();
    readonly BeaconRangingOptions options;


    public SharedBeaconScanTests()
        => this.options = new BeaconRangingOptions { TimeProvider = this.clock };


    BleScanBeaconMonitoringManager CreateMonitoring() => new(
        this.ble,
        new InMemoryRepository(),
        new ServiceCollection().BuildServiceProvider(),
        this.options,
        NullLogger<IBeaconMonitoringManager>.Instance
    );


    [Fact]
    public async Task RangingWhileMonitoring_SharesTheScan()
    {
        using var monitoring = this.CreateMonitoring();
        await monitoring.StartMonitoring(new BeaconRegion("monitor", Uuid));
        Assert.Equal(1, this.ble.ActiveScans);

        var ranging = new BleScanBeaconRangingManager(this.ble, this.options);
        var ranged = new List<Beacon>();
        var errors = new List<Exception>();
        using (ranging.WhenBeaconRanged(new BeaconRegion("range", Uuid)).Subscribe(ranged.Add, errors.Add))
        {
            await WaitFor(() => this.ble.Subscriptions == 2);

            // the scan restarted with the ranging configuration - still exactly one
            Assert.Equal(1, this.ble.ActiveScans);
            Assert.Empty(errors);

            this.ble.Advertise(Uuid, 1, 2);
            Assert.Single(ranged);
        }

        // ranging gone - monitoring carries on with a scan of its own configuration
        await WaitFor(() => this.ble.Subscriptions == 3);
        Assert.Equal(1, this.ble.ActiveScans);

        await monitoring.StopAllMonitoring();
        Assert.Equal(0, this.ble.ActiveScans);
    }


    [Fact]
    public async Task MonitoringWhileRanging_DoesNotFail()
    {
        var ranging = new BleScanBeaconRangingManager(this.ble, this.options);
        var ranged = new List<Beacon>();
        using var rangingSub = ranging.WhenBeaconRanged(new BeaconRegion("range", Uuid)).Subscribe(ranged.Add);
        await WaitFor(() => this.ble.ActiveScans == 1);

        using var monitoring = this.CreateMonitoring();
        await monitoring.StartMonitoring(new BeaconRegion("monitor", Uuid));

        // the ranging scan already satisfies monitoring - nothing restarts, nothing fails
        Assert.Equal(1, this.ble.Subscriptions);
        Assert.Equal(1, this.ble.ActiveScans);
        Assert.Equal(0, this.ble.Rejected);

        this.ble.Advertise(Uuid, 1, 2);
        Assert.Single(ranged);

        // and monitoring heard it too
        var state = await monitoring.RequestState(new BeaconRegion("monitor", Uuid));
        Assert.Equal(BeaconRegionState.Entered, state);
    }


    [Fact]
    public async Task TwoRangingSubscribers_OneScan()
    {
        var ranging = new BleScanBeaconRangingManager(this.ble, this.options);
        using var first = ranging.WhenBeaconRanged(new BeaconRegion("a", Uuid)).Subscribe();
        using var second = ranging.WhenBeaconRanged(new BeaconRegion("b", Uuid, 1)).Subscribe();

        await WaitFor(() => this.ble.ActiveScans == 1);
        await Task.Delay(50);
        Assert.Equal(1, this.ble.Subscriptions);
        Assert.Equal(0, this.ble.Rejected);
    }


    static async Task WaitFor(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
            await Task.Delay(20);

        Assert.True(condition());
    }


    sealed class SingleScanBleManager : IBleManager
    {
        readonly FakePeripheral peripheral = new();
        Subject<ScanResult> current = new();
        int active;
        int subscriptions;
        int rejected;

        public int ActiveScans => this.active;
        public int Subscriptions => this.subscriptions;
        public int Rejected => this.rejected;

        public void Advertise(Guid uuid, ushort major, ushort minor)
            => this.current.OnNext(new ScanResult(
                this.peripheral,
                -60,
                new Advertisement(new ManufacturerData(IBeaconPacket.AppleCompanyId, IBeaconPacket.Build(uuid, major, minor)))
            ));

        public AccessState CurrentAccess => AccessState.Available;
        public IObservable<AccessState> RequestAccess() => Observable.Return(AccessState.Available);
        public IPeripheral? GetKnownPeripheral(string peripheralUuid) => null;
        public bool IsScanning => this.active > 0;
        public void StopScan() { }
        public IEnumerable<IPeripheral> GetConnectedPeripherals() => [];

        // like Android and Linux: a second concurrent scan is refused
        public IObservable<ScanResult> Scan(ScanConfig? scanConfig = null) => Observable.Create<ScanResult>(ob =>
        {
            if (Interlocked.Increment(ref this.active) > 1)
            {
                Interlocked.Decrement(ref this.active);
                Interlocked.Increment(ref this.rejected);
                throw new InvalidOperationException("There is already an active scan");
            }
            Interlocked.Increment(ref this.subscriptions);

            var subject = new Subject<ScanResult>();
            this.current = subject;
            var sub = subject.Subscribe(ob);
            return () =>
            {
                sub.Dispose();
                Interlocked.Decrement(ref this.active);
            };
        });
    }


    sealed record Advertisement(ManufacturerData? ManufacturerData) : IAdvertisementData
    {
        public string? LocalName => null;
        public bool? IsConnectable => false;
        public AdvertisementServiceData[]? ServiceData => null;
        public string[]? ServiceUuids => null;
        public int? TxPower => null;
    }


    sealed class FakePeripheral : IPeripheral
    {
        public string Uuid => "beacon";
        public string? Name => null;
        public int Mtu => 20;
        public ConnectionState Status => ConnectionState.Disconnected;
        public void Connect(ConnectionConfig? config) { }
        public void CancelConnection() { }
        public IObservable<ConnectionState> WhenStatusChanged() => Observable.Never<ConnectionState>();
        public IObservable<BleException> WhenConnectionFailed() => Observable.Never<BleException>();
        public IObservable<Unit> WhenServicesChanged() => Observable.Never<Unit>();
        public IObservable<int> ReadRssi() => throw new NotSupportedException();
        public IObservable<BleServiceInfo> GetService(string serviceUuid) => throw new NotSupportedException();
        public IObservable<IReadOnlyList<BleServiceInfo>> GetServices() => throw new NotSupportedException();
        public IObservable<BleCharacteristicInfo> GetCharacteristic(string serviceUuid, string characteristicUuid) => throw new NotSupportedException();
        public IObservable<IReadOnlyList<BleCharacteristicInfo>> GetCharacteristics(string serviceUuid) => throw new NotSupportedException();
        public IObservable<BleCharacteristicResult> NotifyCharacteristic(string serviceUuid, string characteristicUuid, bool useIndicationsIfAvailable = true) => throw new NotSupportedException();
        public IObservable<BleCharacteristicInfo> WhenCharacteristicSubscriptionChanged(string serviceUuid, string characteristicUuid) => throw new NotSupportedException();
        public IObservable<BleCharacteristicResult> ReadCharacteristic(string serviceUuid, string characteristicUuid) => throw new NotSupportedException();
        public IObservable<BleCharacteristicResult> WriteCharacteristic(string serviceUuid, string characteristicUuid, byte[] data, bool withResponse = true) => throw new NotSupportedException();
        public IObservable<BleDescriptorInfo> GetDescriptor(string serviceUuid, string characteristicUuid, string descriptorUuid) => throw new NotSupportedException();
        public IObservable<IReadOnlyList<BleDescriptorInfo>> GetDescriptors(string serviceUuid, string characteristicUuid) => throw new NotSupportedException();
        public IObservable<BleDescriptorResult> ReadDescriptor(string serviceUuid, string characteristicUuid, string descriptorUuid) => throw new NotSupportedException();
        public IObservable<BleDescriptorResult> WriteDescriptor(string serviceUuid, string characteristicUuid, string descriptorUuid, byte[] data) => throw new NotSupportedException();
    }
}
