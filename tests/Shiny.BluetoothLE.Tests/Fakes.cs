using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;

namespace Shiny.BluetoothLE.Tests;


sealed class FakePeripheral : IPeripheral
{
    public static readonly BleCharacteristicInfo Info = new(new BleServiceInfo("180D"), "2A37", false, CharacteristicProperties.Notify);

    public Subject<BleCharacteristicResult> Notifications { get; } = new();
    public List<byte[]> Writes { get; } = new();
    public List<(string Service, string Characteristic)> NotifyRequests { get; } = new();
    public int ReadCount { get; private set; }

    public string Uuid => "fake";
    public string? Name => "fake";
    public int Mtu { get; set; } = 20;
    public ConnectionState Status => ConnectionState.Connected;

    public void Connect(ConnectionConfig? config) { }
    public void CancelConnection() { }
    public IObservable<ConnectionState> WhenStatusChanged() => Observable.Return(ConnectionState.Connected);
    public IObservable<BleException> WhenConnectionFailed() => Observable.Never<BleException>();
    public IObservable<Unit> WhenServicesChanged() => Observable.Never<Unit>();
    public IObservable<int> ReadRssi() => Observable.Return(-50);
    public IObservable<BleServiceInfo> GetService(string serviceUuid) => throw new NotSupportedException();
    public IObservable<IReadOnlyList<BleServiceInfo>> GetServices() => throw new NotSupportedException();
    public IObservable<BleCharacteristicInfo> GetCharacteristic(string serviceUuid, string characteristicUuid) => throw new NotSupportedException();
    public IObservable<IReadOnlyList<BleCharacteristicInfo>> GetCharacteristics(string serviceUuid) => throw new NotSupportedException();

    public IObservable<BleCharacteristicResult> NotifyCharacteristic(string serviceUuid, string characteristicUuid, bool useIndicationsIfAvailable = true)
    {
        this.NotifyRequests.Add((serviceUuid, characteristicUuid));
        return this.Notifications;
    }

    public IObservable<BleCharacteristicInfo> WhenCharacteristicSubscriptionChanged(string serviceUuid, string characteristicUuid) => Observable.Never<BleCharacteristicInfo>();

    public IObservable<BleCharacteristicResult> ReadCharacteristic(string serviceUuid, string characteristicUuid)
    {
        this.ReadCount++;
        return Observable.Throw<BleCharacteristicResult>(new InvalidOperationException("not readable"));
    }

    public IObservable<BleCharacteristicResult> WriteCharacteristic(string serviceUuid, string characteristicUuid, byte[] data, bool withResponse = true)
    {
        this.Writes.Add(data);
        return Observable.Return(new BleCharacteristicResult(Info, BleCharacteristicEvent.Write, data));
    }

    public IObservable<BleDescriptorInfo> GetDescriptor(string serviceUuid, string characteristicUuid, string descriptorUuid) => throw new NotSupportedException();
    public IObservable<IReadOnlyList<BleDescriptorInfo>> GetDescriptors(string serviceUuid, string characteristicUuid) => throw new NotSupportedException();
    public IObservable<BleDescriptorResult> ReadDescriptor(string serviceUuid, string characteristicUuid, string descriptorUuid) => throw new NotSupportedException();
    public IObservable<BleDescriptorResult> WriteDescriptor(string serviceUuid, string characteristicUuid, string descriptorUuid, byte[] data) => throw new NotSupportedException();
}


sealed class FakeBleManager : IBleManager
{
    int active;

    public int Subscriptions { get; private set; }
    public int ActiveScans => this.active;
    public Subject<ScanResult> Results { get; private set; } = new();

    public AccessState CurrentAccess => AccessState.Available;
    public IObservable<AccessState> RequestAccess() => Observable.Return(AccessState.Available);
    public IPeripheral? GetKnownPeripheral(string peripheralUuid) => null;
    public bool IsScanning => this.active > 0;
    public void StopScan() { }
    public IEnumerable<IPeripheral> GetConnectedPeripherals() => [];

    // like the platforms: one scan at a time
    public IObservable<ScanResult> Scan(ScanConfig? scanConfig = null) => Observable.Create<ScanResult>(ob =>
    {
        if (Interlocked.Increment(ref this.active) > 1)
        {
            Interlocked.Decrement(ref this.active);
            throw new InvalidOperationException("There is already an existing scan");
        }
        this.Subscriptions++;
        this.Results = new Subject<ScanResult>();
        var sub = this.Results.Subscribe(ob);
        return () =>
        {
            sub.Dispose();
            Interlocked.Decrement(ref this.active);
        };
    });
}
