# Shiny BluetoothLE Client API Reference

## Installation

```xml
<PackageReference Include="Shiny.BluetoothLE" Version="4.*" />
```

## Namespaces

```csharp
using Shiny;
using Shiny.BluetoothLE;
using Shiny.BluetoothLE.Managed;
```

## Registration

```csharp
// In MauiProgram.cs or host builder
services.AddBluetoothLE();

// With delegate for background events
services.AddBluetoothLE<MyBleDelegate>();

// iOS/macOS with Apple configuration
services.AddBluetoothLE<MyBleDelegate>(new AppleBleConfiguration(
    ShowPowerAlert: true,
    RestoreIdentifier: "my-ble-app"
));

// iOS/Mac Catalyst - stop CoreBluetooth putting "accessory would like to open app" alerts in front of the
// user when a connect, disconnect or notification happens with the app in the background. All three default
// to true. Turn them off when the app connects from the background on purpose (kept running by location
// updates, say) - NotifyOnNotification in particular is an alert per packet for a streaming device.
services.AddBluetoothLE(new AppleBleConfiguration
{
    NotifyOnConnection = false,
    NotifyOnDisconnection = false,
    NotifyOnNotification = false
});
```

---

## Enums

### AccessState (namespace: Shiny)

```csharp
public enum AccessState
{
    Unknown,         // Permission not yet checked or unknown OS state
    NotSupported,    // API not supported on current device or platform
    NotSetup,        // Missing manifest/plist/appx configuration
    Disabled,        // Service disabled by user
    Restricted,      // Permission granted in limited fashion (e.g. foreground only)
    Denied,          // User denied permission
    Available        // All necessary permissions granted
}
```

### ConnectionState

```csharp
public enum ConnectionState
{
    Disconnected,
    Disconnecting,
    Connected,
    Connecting
}
```

### CharacteristicProperties (Flags enum)

```csharp
[Flags]
public enum CharacteristicProperties
{
    Broadcast                  = 1,
    Read                       = 2,
    WriteWithoutResponse       = 4,
    Write                      = 8,
    Notify                     = 16,
    Indicate                   = 32,
    AuthenticatedSignedWrites  = 64,
    ExtendedProperties         = 128,
    NotifyEncryptionRequired   = 256,
    IndicateEncryptionRequired = 512
}
```

### BleCharacteristicEvent

```csharp
public enum BleCharacteristicEvent
{
    Read,
    Write,
    WriteWithoutResponse,
    Notification
}
```

### PairingState

```csharp
public enum PairingState
{
    NotPaired,
    Paired
}
```

### TransactionState

```csharp
public enum TransactionState
{
    Active,
    Committing,
    Committed,
    Aborted
}
```

### ManagedScanListAction

```csharp
public enum ManagedScanListAction
{
    Add,
    Update,
    Remove,
    Clear
}
```

---

## Records / Models

### ScanConfig

```csharp
// Filters scan to peripherals that advertise specified service UUIDs
// iOS: you must set this to initiate a background scan
public record ScanConfig(params string[] ServiceUuids);
```

### AndroidScanConfig (Android only, extends ScanConfig)

```csharp
public record AndroidScanConfig(
    ScanMode ScanMode = ScanMode.Balanced,
    bool UseScanBatching = false,                  // Enable scan batching if supported
    bool IncludeExtendedAdvertisements = true,     // true (default) = legacy + BT5 extended (when chipset supports it); false = legacy only
    params string[] ServiceUuids
) : ScanConfig(ServiceUuids)
{
    // OR'd with the service UUID filters - for peripherals that advertise no service UUID
    public AndroidManufacturerDataFilter[] ManufacturerData { get; init; } = [];
}

public record AndroidManufacturerDataFilter(ushort CompanyId, byte[] DataPrefix);
```

> Android stops delivering results from an **unfiltered** scan while the screen is off. A background scan needs at least one service UUID or `ManufacturerData` filter, e.g. `new AndroidScanConfig(ScanMode.LowPower) { ManufacturerData = [new(0x004C, [0x02, 0x15])] }` for iBeacons.

> `IncludeExtendedAdvertisements` defaults to `true`, so scans discover both legacy and Bluetooth 5 extended advertisements automatically. Shiny only enables extended scanning when the chipset reports `IsLeExtendedAdvertisingSupported`, and always pairs `setLegacy(false)` with all-PHY scanning so legacy advertisements (what most peripherals send) are never suppressed. Set it to `false` only if you specifically want a legacy-only scan.

### ScanResult

```csharp
public record ScanResult(
    IPeripheral Peripheral,
    int Rssi,
    IAdvertisementData AdvertisementData
);
```

### ConnectionConfig

```csharp
// true (default): the link is re-established after a drop or power cycle on every platform.
//   Android - the OS holds a pending background connect; Shiny re-issues ConnectGatt after a
//             drop (the GATT client has to be closed on disconnect, which cancels it), throttled
//             to one attempt per second
//   Apple   - retries on disconnect and on a failed connect, cancelling the pending connection first
//   Windows - GattSession with MaintainConnection keeps the OS holding the link
// false: faster initial connection, but you own reconnecting.
// CancelConnection() disposes the auto-reconnect - call Connect() again to re-arm it.
public record ConnectionConfig(bool AutoConnect = true);
```

### AndroidConnectionConfig (Android only, extends ConnectionConfig)

```csharp
public record AndroidConnectionConfig(
    bool AutoConnect = true,
    GattConnectionPriority ConnectionPriority = GattConnectionPriority.Balanced
) : ConnectionConfig(AutoConnect);
```

### AppleBleConfiguration (iOS/macOS only)

```csharp
public record AppleBleConfiguration(
    bool ShowPowerAlert = false,           // Show alert when Bluetooth is powered off
    string? RestoreIdentifier = null,      // Restoration key for background restoration
    DispatchQueue? DispatchQueue = null     // Dispatch queue for CBCentralManager
)
{
    // iOS/Mac Catalyst PeripheralConnectionOptions passed on every connect (5.8.1+). Each asks the system to
    // show an "accessory would like to open app" alert when the event happens with the app out of the foreground.
    public bool NotifyOnConnection { get; init; } = true;
    public bool NotifyOnDisconnection { get; init; } = true;
    public bool NotifyOnNotification { get; init; } = true;   // an alert per notification while backgrounded
}
```

### BleServiceInfo

```csharp
public record BleServiceInfo(string Uuid);
```

### BleCharacteristicInfo

```csharp
public record BleCharacteristicInfo(
    BleServiceInfo Service,
    string Uuid,
    bool IsNotifying,
    CharacteristicProperties Properties
);
```

### BleDescriptorInfo

```csharp
public record BleDescriptorInfo(
    BleCharacteristicInfo Characteristic,
    string Uuid
);
```

### BleCharacteristicResult

```csharp
public record BleCharacteristicResult(
    BleCharacteristicInfo Characteristic,
    BleCharacteristicEvent Event,
    byte[]? Data
);
```

### BleDescriptorResult

```csharp
public record BleDescriptorResult(
    BleDescriptorInfo Descriptor,
    byte[]? Data
);
```

### AdvertisementServiceData

```csharp
public record AdvertisementServiceData(
    string Uuid,    // The service UUID
    byte[] Data     // The service data bytes
);
```

### ManufacturerData

```csharp
public record ManufacturerData(
    ushort CompanyId,  // Bluetooth SIG assigned company identifier
    byte[] Data        // Manufacturer data bytes
);
```

### BleWriteSegment

```csharp
public record BleWriteSegment(
    byte[] Chunk,
    int Position,
    int TotalLength
);
```

### DeviceInfo

```csharp
public record DeviceInfo(
    string? SystemId = null,
    string? ManufacturerName = null,
    string? ModelNumber = null,
    string? SerialNumber = null,
    string? FirmwareRevision = null,
    string? HardwareRevision = null,
    string? SoftwareRevision = null
);
```

---

## Exceptions

### BleException

```csharp
// Base exception for BLE operations
public class BleException : Exception
{
    public BleException(string message);
    public BleException(string message, Exception exception);
}
```

### BleOperationException

```csharp
// Exception with GATT status code details
public class BleOperationException : BleException
{
    public BleOperationException(string message, int gattStatusCode);
    public int GattStatusCode { get; }
}
```

### GattReliableWriteTransactionException

```csharp
public class GattReliableWriteTransactionException : Exception
{
    public GattReliableWriteTransactionException(string msg);
}
```

---

## Interfaces

### IBleManager

```csharp
// Main entry point for BLE client operations. Inject via DI.
public interface IBleManager
{
    // Gets current access state without prompting: Denied/Unknown for permissions, otherwise the
    // adapter state (Available, or Disabled when Bluetooth is off)
    AccessState CurrentAccess { get; }

    // Requests necessary permissions for BLE usage
    IObservable<AccessState> RequestAccess();

    // Get a known peripheral from the last scan result by its UUID
    IPeripheral? GetKnownPeripheral(string peripheralUuid);

    // Gets whether a scan is currently active
    bool IsScanning { get; }

    // Stop any current scan
    void StopScan();

    // Gets peripherals currently connected by your app
    IEnumerable<IPeripheral> GetConnectedPeripherals();

    // Start scanning for BLE peripherals (only one scan at a time)
    IObservable<ScanResult> Scan(ScanConfig? scanConfig = null);
}
```

### IPeripheral

```csharp
// Represents a discovered BLE peripheral
public interface IPeripheral
{
    string Uuid { get; }
    string? Name { get; }

    // Usable payload per GATT operation = negotiated ATT MTU - 3 (ATT header).
    // Fragment writes to exactly this value - do NOT subtract 3 again. Starts at 20.
    int Mtu { get; }

    ConnectionState Status { get; }

    // Connect to the peripheral
    void Connect(ConnectionConfig? config);

    // Cancel connection - YOU MUST call this to clean up connections
    void CancelConnection();

    // Monitor connection status changes
    IObservable<ConnectionState> WhenStatusChanged();

    // Monitor connection failures
    IObservable<BleException> WhenConnectionFailed();

    // Fires when services on the peripheral change
    IObservable<Unit> WhenServicesChanged();

    // Read the peripheral RSSI
    IObservable<int> ReadRssi();

    // Get a known service (pulls from cache, discovers if not found)
    IObservable<BleServiceInfo> GetService(string serviceUuid);

    // Discover all services (forces fresh cache rebuild)
    IObservable<IReadOnlyList<BleServiceInfo>> GetServices();

    // Get a characteristic (throws BleException if not found)
    IObservable<BleCharacteristicInfo> GetCharacteristic(string serviceUuid, string characteristicUuid);

    // Discover characteristics for a specific service
    IObservable<IReadOnlyList<BleCharacteristicInfo>> GetCharacteristics(string serviceUuid);

    // Subscribe to characteristic notifications (auto-reconnect if observable kept alive)
    IObservable<BleCharacteristicResult> NotifyCharacteristic(string serviceUuid, string characteristicUuid, bool useIndicationsIfAvailable = true);

    // Watch for subscription state changes on a characteristic
    IObservable<BleCharacteristicInfo> WhenCharacteristicSubscriptionChanged(string serviceUuid, string characteristicUuid);

    // Read a characteristic value
    IObservable<BleCharacteristicResult> ReadCharacteristic(string serviceUuid, string characteristicUuid);

    // Write to a characteristic (with or without response)
    IObservable<BleCharacteristicResult> WriteCharacteristic(string serviceUuid, string characteristicUuid, byte[] data, bool withResponse = true);

    // Get a specific descriptor (throws if not found)
    IObservable<BleDescriptorInfo> GetDescriptor(string serviceUuid, string characteristicUuid, string descriptorUuid);

    // Get all descriptors for a characteristic
    IObservable<IReadOnlyList<BleDescriptorInfo>> GetDescriptors(string serviceUuid, string characteristicUuid);

    // Read a descriptor value
    IObservable<BleDescriptorResult> ReadDescriptor(string serviceUuid, string characteristicUuid, string descriptorUuid);

    // Write a descriptor value
    IObservable<BleDescriptorResult> WriteDescriptor(string serviceUuid, string characteristicUuid, string descriptorUuid, byte[] data);
}
```

### IAdvertisementData

```csharp
// Data contained in a BLE advertisement packet
public interface IAdvertisementData
{
    string? LocalName { get; }                      // Local name broadcast by the peripheral
    bool? IsConnectable { get; }                    // Whether the peripheral is connectable
    AdvertisementServiceData[]? ServiceData { get; } // Service data entries
    ManufacturerData? ManufacturerData { get; }     // Manufacturer-specific data
    string[]? ServiceUuids { get; }                  // Advertised service UUIDs
    int? TxPower { get; }                            // Transmit power level in dBm
}
```

### IBleDelegate

```csharp
// Delegate for background BLE events
public interface IBleDelegate
{
    // Fires when the adapter state changes (foreground or background)
    Task OnAdapterStateChanged(AccessState state);

    // Fires when a device connects (foreground or background)
    Task OnPeripheralStateChanged(IPeripheral peripheral);
}

// Convenience base class with no-op implementations
public abstract class BleDelegate : IBleDelegate
{
    public virtual Task OnAdapterStateChanged(AccessState state) => Task.CompletedTask;
    public virtual Task OnPeripheralStateChanged(IPeripheral peripheral) => Task.CompletedTask;
}
```

### IManagedScan

```csharp
// Managed BLE scan maintaining an observable collection of discovered peripherals
public interface IManagedScan : IDisposable
{
    // Time after which peripherals are removed if not re-detected
    TimeSpan? ClearTime { get; }

    // Buffer time span for batching scan results
    TimeSpan BufferTimeSpan { get; }

    // Whether the scan is currently running
    bool IsScanning { get; }

    // Observable collection of discovered peripherals (bindable)
    INotifyReadOnlyCollection<ManagedScanResult> Peripherals { get; }

    // Current scan configuration
    ScanConfig? ScanConfig { get; }

    // Scheduler used for collection updates
    IScheduler? Scheduler { get; }

    // Gets all currently connected peripherals from scan results
    IEnumerable<IPeripheral> GetConnectedPeripherals();

    // Starts the managed BLE scan
    Task Start(
        ScanConfig? scanConfig = null,
        Func<ScanResult, bool>? predicate = null,
        IScheduler? scheduler = null,
        TimeSpan? bufferTime = null,
        TimeSpan? clearTime = null
    );

    // Stops the managed BLE scan
    void Stop();

    // Observable that emits scan list change events
    IObservable<(ManagedScanListAction Action, ManagedScanResult? ScanResult)> WhenScan();
}
```

### ManagedScanResult

```csharp
// Result item in the managed scan observable collection
// Implements INotifyPropertyChanged and IAdvertisementData
public class ManagedScanResult : NotifyPropertyChanged, IAdvertisementData
{
    public IPeripheral Peripheral { get; }
    public IAdvertisementData? FullAdvertisementData { get; }
    public bool IsConnected { get; }               // Convenience: Peripheral.Status == Connected
    public string Uuid { get; }                     // Convenience: Peripheral.Uuid
    public bool? IsConnectable { get; }
    public string? Name { get; }
    public int Rssi { get; }
    public int? TxPower { get; }
    public ManufacturerData? ManufacturerData { get; }
    public DateTimeOffset LastSeen { get; }
    public string? LocalName { get; }
    public string[]? ServiceUuids { get; }
    public AdvertisementServiceData[]? ServiceData { get; }
}
```

---

## Feature Interfaces (Optional Capabilities)

### INativeBleManager / INativePeripheral

```csharp
// Prefer the GetNativeObject() / GetNativeObject<T>() extensions (FeatureNative) - null on Blazor WebAssembly
public interface INativeBleManager : IBleManager
{
    // CBCentralManager (Apple, null until first used), BluetoothManager (Android),
    // BluetoothAdapter (Windows, null until a radio is resolved), BlueZ adapter object path string (Linux)
    object? NativeObject { get; }

    // raised when the platform creates it (first use on Apple/Linux, each radio selection on Windows);
    // never on Android. Prefer bleManager.WhenNativeObjectLoaded(), which also emits an existing object
    event EventHandler<object>? NativeObjectLoaded;

    // EXPERTS ONLY - replaces the object Shiny would create; before first use only (else InvalidOperationException),
    // wrong type -> ArgumentException. CBCentralManager (Shiny becomes its delegate), BluetoothManager,
    // BluetoothAdapter (must support LE), or on Linux an adapter path string ("/org/bluez/hci1") / connected DBusConnection.
    // Extension IBleManager.SetNativeObjectAsync throws NotSupportedException on Blazor.
    // Typed: Apple SetManager(CBCentralManager), Android SetNative(BluetoothManager),
    //        Windows SetAdapterAsync(BluetoothAdapter, ct), Linux SetConnection(DBusConnection?, string? adapterObjectPath)
    Task SetNativeObjectAsync(object native, CancellationToken cancelToken = default);
}

public interface INativePeripheral : IPeripheral
{
    // CBPeripheral (Apple), BluetoothDevice (Android), BluetoothLEDevice (Windows, null once cancelled),
    // BlueZ device object path string (Linux)
    object? NativeObject { get; }
}

var central = bleManager.GetNativeObject<CoreBluetooth.CBCentralManager>();
bleManager.WhenNativeObjectLoaded().Subscribe(native => { /* CBCentralManager, BluetoothManager, ... */ });
var device = peripheral.GetNativeObject<Android.Bluetooth.BluetoothDevice>();
```

### ICanRequestMtu

```csharp
// Cast check: peripheral is ICanRequestMtu
// Prefer using TryRequestMtu() extension instead
public interface ICanRequestMtu : IPeripheral
{
    // requestValue is an ATT MTU (includes the 3-byte header) - it goes straight to
    // BluetoothGatt.requestMtu(). The emitted value is the resulting PAYLOAD (ATT MTU - 3)
    // and is the new IPeripheral.Mtu. Requesting 512 typically emits 509.
    IObservable<int> RequestMtu(int requestValue);
}
```

### ICanPairPeripherals

```csharp
// Cast check: peripheral is ICanPairPeripherals
// Prefer using TryPairingRequest() extension instead
public interface ICanPairPeripherals : IPeripheral
{
    // Send a pairing request
    IObservable<bool> PairingRequest(string? pin = null);

    // Current pairing status
    PairingState PairingStatus { get; }
}
```

### ICanViewPairedPeripherals

```csharp
// Cast check: bleManager is ICanViewPairedPeripherals
// Prefer using TryGetPairedPeripherals() extension instead
public interface ICanViewPairedPeripherals : IBleManager
{
    // Get list of paired peripherals
    IReadOnlyList<IPeripheral> GetPairedPeripherals();
}
```

### ICanDoTransactions

```csharp
// Cast check: peripheral is ICanDoTransactions
// Prefer using TryBeginTransaction() extension instead
public interface ICanDoTransactions : IPeripheral
{
    IGattReliableWriteTransaction BeginReliableWriteTransaction();
}
```

### IGattReliableWriteTransaction

```csharp
public interface IGattReliableWriteTransaction : IDisposable
{
    TransactionState Status { get; }
    IObservable<BleCharacteristicResult> Write(IPeripheral peripheral, string serviceUuid, string characteristicUuid, byte[] data);
    IObservable<Unit> Commit();
    void Abort();
}
```

### ICanL2Cap

Opens an L2CAP Connection-Oriented Channel to a peripheral that has published a PSM.

```csharp
// Cast check: peripheral is ICanL2Cap
// Prefer using IsL2CapAvailable() / TryOpenL2CapChannel() instead
public interface ICanL2Cap : IPeripheral
{
    /// <param name="psm">The PSM advertised by the peripheral.</param>
    /// <param name="secure">
    /// On Android, when true requests an encrypted/authenticated channel (API 29+).
    /// On Apple platforms this flag is ignored — security is determined by how the
    /// peripheral published the channel.
    /// </param>
    IObservable<L2CapChannel> OpenL2CapChannel(ushort psm, bool secure);
}
```

### L2CapChannel (record, namespace `Shiny.BluetoothLE`)

An open L2CAP CoC. Lives in `Shiny.BluetoothLE.Common` so the same type is used by both client and hosting libraries.

```csharp
public record L2CapChannel(
    ushort Psm,                                    // PSM the channel was opened on
    string Identifier,                             // Remote peer identifier (peripheral UUID on Apple, MAC address on Android)
    Func<byte[], IObservable<Unit>> Write,         // Returns an observable that completes when bytes are queued
    IObservable<byte[]> DataReceived,              // Hot; completes on remote close, OnError on I/O failure
    Action? OnDispose = null                       // Optional cleanup invoked by Dispose()
) : IDisposable
{
    public void Dispose();                         // Closes streams / disposes the socket
}
```

---

## Extension Methods

### IBleManager Extensions (BleManagerExtensions)

```csharp
public static class BleManagerExtensions
{
    // Scan until a peripheral with a specific name is found
    static IObservable<IPeripheral> ScanUntilPeripheralFound(this IBleManager bleManager, string peripheralName);

    // Scan until first peripheral advertising a specific service UUID is found
    static IObservable<IPeripheral> ScanUntilFirstPeripheralFound(this IBleManager bleManager, string serviceUuid);

    // Scan for distinct peripherals only (no duplicate scan responses)
    static IObservable<IPeripheral> ScanForUniquePeripherals(this IBleManager bleManager, ScanConfig? config = null);
}
```

### IBleManager Extensions (ManagedExtensions)

```csharp
public static class ManagedExtensions
{
    // Create a managed scanner instance
    static IManagedScan CreateManagedScanner(this IBleManager bleManager);
}
```

### IPeripheral Extensions (PeripheralExtensions)

```csharp
public static class PeripheralExtensions
{
    // Check if peripheral is currently connected
    static bool IsConnected(this IPeripheral peripheral);

    // Connect if not already connected (completing observable)
    static IObservable<IPeripheral> WithConnectIf(this IPeripheral peripheral, ConnectionConfig? config = null);

    // Observe connected state changes
    static IObservable<IPeripheral> WhenConnected(this IPeripheral peripheral);

    // Observe disconnected state changes
    static IObservable<IPeripheral> WhenDisconnected(this IPeripheral peripheral);

    // Overloads accepting BleCharacteristicInfo/BleDescriptorInfo instead of UUIDs:
    static IObservable<BleCharacteristicResult> NotifyCharacteristic(this IPeripheral peripheral, BleCharacteristicInfo info, bool useIndicationsIfAvailable = true);
    static IObservable<BleCharacteristicResult> ReadCharacteristic(this IPeripheral peripheral, BleCharacteristicInfo info);
    static IObservable<BleCharacteristicResult> WriteCharacteristic(this IPeripheral peripheral, BleCharacteristicInfo info, byte[] data, bool withResponse = true);
    static IObservable<IReadOnlyList<BleDescriptorInfo>> GetDescriptors(this IPeripheral peripheral, BleCharacteristicInfo info);
    static IObservable<BleDescriptorResult> WriteDescriptor(this IPeripheral peripheral, BleDescriptorInfo info, byte[] data);
    static IObservable<BleDescriptorResult> ReadDescriptor(this IPeripheral peripheral, BleDescriptorInfo info);
}
```

### Async Extensions (AsyncExtensions)

```csharp
public static class AsyncExtensions
{
    // Request BLE access/permissions
    static Task<AccessState> RequestAccessAsync(this IBleManager manager);

    // Connect and wait for success (default 30s timeout)
    static Task ConnectAsync(this IPeripheral peripheral, ConnectionConfig? config = null, CancellationToken cancelToken = default, TimeSpan? timeout = null);

    // Disconnect and wait for success (default 30s timeout)
    static Task DisconnectAsync(this IPeripheral peripheral, CancellationToken cancelToken = default, TimeSpan? timeout = null);

    // Wait for a characteristic notification subscription to be established
    static Task WaitForCharacteristicSubscriptionAsync(this IPeripheral peripheral, string serviceUuid, string characteristicUuid, CancellationToken cancellationToken = default);

    // Get all services
    static Task<IReadOnlyList<BleServiceInfo>> GetServicesAsync(this IPeripheral peripheral, CancellationToken cancelToken = default);

    // Get a specific service
    static Task<BleServiceInfo> GetServiceAsync(this IPeripheral peripheral, string serviceUuid, CancellationToken cancelToken = default);

    // Get all characteristics across all services (default 10s timeout)
    static Task<IReadOnlyList<BleCharacteristicInfo>> GetAllCharacteristicsAsync(this IPeripheral peripheral, CancellationToken cancelToken = default, TimeSpan? timeout = null);

    // Get characteristics for a specific service (default 10s timeout)
    static Task<IReadOnlyList<BleCharacteristicInfo>> GetCharacteristicsAsync(this IPeripheral peripheral, string serviceUuid, CancellationToken cancelToken = default, TimeSpan? timeout = null);

    // Get a specific characteristic
    static Task<BleCharacteristicInfo> GetCharacteristicAsync(this IPeripheral peripheral, string serviceUuid, string characteristicUuid, CancellationToken cancelToken = default);

    // Get descriptors for a characteristic
    static Task<IReadOnlyList<BleDescriptorInfo>> GetDescriptorsAsync(this IPeripheral peripheral, string serviceUuid, string characteristicUuid, CancellationToken cancelToken = default);

    // Write to a characteristic (default 3s timeout)
    static Task<BleCharacteristicResult> WriteCharacteristicAsync(this IPeripheral peripheral, string serviceUuid, string characteristicUuid, byte[] data, bool withResponse = true, CancellationToken cancelToken = default, int timeoutMs = 3000);

    // Read a characteristic (default 3s timeout)
    static Task<BleCharacteristicResult> ReadCharacteristicAsync(this IPeripheral peripheral, string serviceUuid, string characteristicUuid, CancellationToken cancelToken = default, int timeoutMs = 3000);

    // Read a descriptor (default 3s timeout)
    static Task<BleDescriptorResult> ReadDescriptorAsync(this IPeripheral peripheral, string serviceUuid, string characteristicUuid, string descriptorUuid, CancellationToken cancelToken = default, int timeoutMs = 3000);

    // Write a descriptor (default 3s timeout)
    static Task<BleDescriptorResult> WriteDescriptorAsync(this IPeripheral peripheral, string serviceUuid, string characteristicUuid, string descriptorUuid, byte[] data, CancellationToken cancelToken = default, int timeoutMs = 3000);

    // Read device information service (default 3s timeout)
    static Task<DeviceInfo> ReadDeviceInformationAsync(this IPeripheral peripheral, CancellationToken cancelToken = default, int timeoutMs = 3000);

    // Read RSSI (default 3s timeout)
    static Task<int> ReadRssiAsync(this IPeripheral peripheral, CancellationToken cancelToken = default, int timeoutMs = 3000);

    // Overloads accepting BleCharacteristicInfo/BleDescriptorInfo:
    static Task<BleCharacteristicResult> ReadCharacteristicAsync(this IPeripheral peripheral, BleCharacteristicInfo info, CancellationToken cancelToken = default, int timeoutMs = 3000);
    static Task<BleCharacteristicResult> WriteCharacteristicAsync(this IPeripheral peripheral, BleCharacteristicInfo info, byte[] data, bool withResponse = true, CancellationToken cancelToken = default, int timeoutMs = 3000);
    static Task<IReadOnlyList<BleDescriptorInfo>> GetDescriptorsAsync(this IPeripheral peripheral, BleCharacteristicInfo info, CancellationToken cancelToken = default);
    static Task<BleDescriptorResult> WriteDescriptorAsync(this IPeripheral peripheral, BleDescriptorInfo info, byte[] data, CancellationToken cancelToken = default, int timeoutMs = 3000);
    static Task<BleDescriptorResult> ReadDescriptorAsync(this IPeripheral peripheral, BleDescriptorInfo info, CancellationToken cancelToken = default, int timeoutMs = 3000);
}
```

### Characteristic Extensions (CharacteristicExtensions)

```csharp
public static class CharacteristicExtensions
{
    // Discover all characteristics across all services on a peripheral
    static IObservable<IReadOnlyList<BleCharacteristicInfo>> GetAllCharacteristics(this IPeripheral peripheral);

    // Write a stream to a characteristic in MTU-sized chunks
    static IObservable<BleWriteSegment> WriteCharacteristicBlob(this IPeripheral peripheral, string serviceUuid, string characteristicUuid, Stream stream, TimeSpan? packetSendTimeout = null);

    // Property check helpers on BleCharacteristicInfo:
    static bool CanRead(this BleCharacteristicInfo ch);
    static bool CanWriteWithResponse(this BleCharacteristicInfo ch);
    static bool CanWriteWithoutResponse(this BleCharacteristicInfo ch);
    static bool CanWrite(this BleCharacteristicInfo ch);
    static bool CanNotifyOrIndicate(this BleCharacteristicInfo ch);
    static bool CanNotify(this BleCharacteristicInfo ch);
    static bool CanIndicate(this BleCharacteristicInfo ch);

    // Assertion helpers (throw InvalidOperationException if capability missing):
    static void AssertWrite(this BleCharacteristicInfo characteristic, bool withResponse);
    static void AssertRead(this BleCharacteristicInfo characteristic);
    static void AssertNotify(this BleCharacteristicInfo characteristic);

    // Standard BLE service readers:
    static IObservable<DeviceInfo> ReadDeviceInformation(this IPeripheral peripheral);
    static IObservable<int> ReadBatteryInformation(this IPeripheral peripheral);
    static IObservable<int> HeartRateSensor(this IPeripheral peripheral);   // notifications on 0x2A37, bpm parsed from the flags (UINT8/UINT16)
}
```

### Message Extensions (MessageExtensions)

Messages longer than one GATT operation, framed with `BleMessageFraming`. The peripheral must speak the same format -
a `Shiny.BluetoothLE.Hosting` service using `NotifyMessage` and a `BleMessageReassembler`.

```csharp
public static class MessageExtensions
{
    // splits to peripheral.Mtu and writes each fragment in order; calls for the same peripheral + characteristic
    // are serialised. timeoutMs applies to each fragment's write
    static Task WriteCharacteristicMessageAsync(
        this IPeripheral peripheral,
        string serviceUuid,
        string characteristicUuid,
        byte[] message,
        bool withResponse = true,
        CancellationToken cancellationToken = default,
        int timeoutMs = 3000
    );

    // cold; each subscription subscribes to the characteristic and owns a reassembler. Emits one byte[] per complete
    // message; a broken or oversized message is dropped silently and the stream continues
    static IObservable<byte[]> NotifyCharacteristicMessages(
        this IPeripheral peripheral,
        string serviceUuid,
        string characteristicUuid,
        bool useIndicationsIfAvailable = true,
        int maxMessageBytes = BleMessageFraming.DefaultMaxMessageBytes   // 64 KB
    );
}
```

### BleMessageFraming / BleMessageReassembler (namespace `Shiny.BluetoothLE`)

The format, in `Shiny.BluetoothLE.Common` and shared with the hosting library. One header byte per fragment:
bit 7 START, bit 6 END, bits 0-5 sequence number (wraps at 64). A message that fits in one fragment has both flags set.

```csharp
public static class BleMessageFraming
{
    public const int MinimumPayload = 20;
    public const int HeaderSize = 1;
    public const int DefaultMaxMessageBytes = 64 * 1024;

    static int PayloadPerFragment(int mtu);                                    // max(20, mtu) - 1; mtu is IPeripheral.Mtu
    static IReadOnlyList<byte[]> Encode(ReadOnlySpan<byte> message, int mtu);
}

// one per link and direction, never shared; not thread-safe
public sealed class BleMessageReassembler
{
    public BleMessageReassembler(int maxMessageBytes = BleMessageFraming.DefaultMaxMessageBytes);
    public bool IsInMessage { get; }
    public void Reset();
    public BleMessageFrameResult Push(ReadOnlySpan<byte> fragment, out byte[]? message);   // error results have already reset
}

public enum BleMessageFrameResult { Partial, Complete, Malformed, OutOfSequence, TooLarge }
```

### Feature Extensions (MTU)

```csharp
public static class FeatureMtu
{
    // Check if ATT MTU requests are supported (Android only)
    static bool CanRequestMtu(this IPeripheral peripheral);

    // requestedValue is an ATT MTU; the result is the usable payload (ATT MTU - 3),
    // same units as IPeripheral.Mtu. Returns the current Mtu unchanged if unsupported.
    static IObservable<int> TryRequestMtu(this IPeripheral peripheral, int requestedValue);

    // Async version (default 5s timeout) - also returns the payload size
    static Task<int> TryRequestMtuAsync(this IPeripheral peripheral, int requestedValue, int timeoutMillis = 5000, CancellationToken cancelToken = default);
}
```

### Feature Extensions (Pairing)

```csharp
public static class FeaturePairing
{
    // Check if viewing paired peripherals is supported on the manager
    static bool CanViewPairedPeripherals(this IBleManager centralManager);

    // Check if pairing requests are supported on the peripheral
    static bool IsPairingRequestsAvailable(this IPeripheral peripheral);

    // Get paired peripherals if supported, otherwise empty list
    static IReadOnlyList<IPeripheral> TryGetPairedPeripherals(this IBleManager centralManager);

    // Get pairing status if supported, otherwise null
    static PairingState? TryGetPairingStatus(this IPeripheral peripheral);

    // Request pairing if supported, otherwise null
    static IObservable<bool?> TryPairingRequest(this IPeripheral peripheral, string? pin = null);
}
```

### Feature Extensions (Reliable Write Transactions)

```csharp
public static class Feature_Transactions
{
    // Begin a reliable write transaction if supported, otherwise null
    static IGattReliableWriteTransaction? TryBeginTransaction(this IPeripheral peripheral);

    // Check if reliable transactions are available
    static bool IsReliableTransactionsAvailable(this IPeripheral peripheral);
}
```

### Feature Extensions (L2CAP)

```csharp
public static class FeatureL2Cap
{
    // Returns true when the peripheral's platform supports ICanL2Cap
    static bool IsL2CapAvailable(this IPeripheral peripheral);

    // Opens an L2CAP channel if supported; emits Empty otherwise
    static IObservable<L2CapChannel> TryOpenL2CapChannel(this IPeripheral peripheral, ushort psm, bool secure);

    // Opens a channel to a host running L2CapTicketBroker and claims the ticket on it.
    // Throws NotSupportedException without L2CAP, L2CapTicketException when the host refuses the ticket
    static Task<L2CapChannelStream> OpenL2CapTicketChannel(
        this IPeripheral peripheral,
        ushort psm,
        string token,
        bool secure = true,                                        // must match the broker's Secure (default true)
        int maxWriteSize = L2CapChannelStream.DefaultMaxWriteSize, // 4096
        CancellationToken cancellationToken = default
    );
}
```

### L2CAP Tickets (L2CapTickets, namespace `Shiny.BluetoothLE`)

The handshake that lets a host share one PSM between many authorised transfers. The host issues a single-use token
over an authenticated route; the first thing the central writes on the channel is that token.

```
central -> host   hello   "SL2T" [version:1] [length:1] [token:32 ASCII]
host -> central   accept  "SL2T" [version:1] [status:1]
```

```csharp
public static class L2CapTickets
{
    public const byte ProtocolVersion = 1;
    public const int TokenLength = 32;
    public const int HelloLength = 38;
    public const int AcceptLength = 6;

    // present a ticket on a channel you opened; returns the channel as a stream once accepted.
    // timeout defaults to 20s. On any failure the channel is disposed
    static Task<L2CapChannelStream> ClaimTicket(
        this L2CapChannel channel,
        string token,
        int maxWriteSize = L2CapChannelStream.DefaultMaxWriteSize,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default
    );

    // frame helpers - only needed to speak the protocol without ClaimTicket / L2CapTicketBroker
    static string CreateToken();
    static byte[] CreateHello(string token);
    static L2CapTicketStatus ReadHello(ReadOnlySpan<byte> frame, out string token);
    static byte[] CreateAccept(L2CapTicketStatus status);
    static L2CapTicketStatus ReadAccept(ReadOnlySpan<byte> frame);
}

public enum L2CapTicketStatus : byte
{
    Accepted = 0,
    UnknownTicket = 1,     // never issued, or expired - request the transfer again
    VersionMismatch = 2,
    Malformed = 3,
    AlreadyClaimed = 4,    // tokens are single use
    Busy = 5
}

public class L2CapTicketException : BleException
{
    L2CapTicketStatus Status { get; }
}
```

### L2CapChannelStream (class, namespace `Shiny.BluetoothLE`)

An open `L2CapChannel` as a `System.IO.Stream`.

```csharp
public sealed class L2CapChannelStream : Stream
{
    public const int DefaultMaxWriteSize = 4096;
    public L2CapChannelStream(L2CapChannel channel, int maxWriteSize = DefaultMaxWriteSize, bool leaveOpen = false);

    public L2CapChannel Channel { get; }
    public int MaxWriteSize { get; set; }      // larger writes are split
    public long BytesRead { get; }
    public long BytesWritten { get; }
    // async only: Read/Write throw NotSupportedException; CanSeek = false; ReadAsync returns 0 once the peer closes
    // Dispose closes the channel unless leaveOpen
}

public static class L2CapChannelStreamExtensions
{
    static L2CapChannelStream AsStream(this L2CapChannel channel, int maxWriteSize = L2CapChannelStream.DefaultMaxWriteSize, bool leaveOpen = false);
}
```

Create the stream as soon as the channel opens - it subscribes to `DataReceived` on construction, and earlier bytes
are lost. It reads through the same buffered reader as the file-transfer helpers, so the two can share a channel in turn.

### L2CAP File Transfer — peripheral one-liners (PeripheralL2CapFileTransferExtensions)

Open a channel, run one transfer, close the channel. The peer must be serving the Shiny L2CAP file
transfer protocol (`IBleHostingManager.OpenL2CapFileServer(...)`). Throws `NotSupportedException` when
the platform has no L2CAP support.

```csharp
public static class PeripheralL2CapFileTransferExtensions
{
    static Task<L2CapTransferResult> UploadFile(
        this IPeripheral peripheral,
        ushort psm,
        string localFilePath,
        string? remoteFileName = null,          // defaults to the local file name
        bool secure = false,
        Action<TransferProgress>? onProgress = null,
        L2CapTransferOptions? options = null,
        CancellationToken cancellationToken = default
    );

    static Task<L2CapTransferResult> DownloadFile(
        this IPeripheral peripheral,
        ushort psm,
        string remoteFileName,
        string localFilePath,
        bool secure = false,
        Action<TransferProgress>? onProgress = null,
        L2CapTransferOptions? options = null,
        CancellationToken cancellationToken = default
    );

    // Rx flavours - emit progress, complete when done, dispose to cancel
    static IObservable<TransferProgress> UploadFileWithProgress(this IPeripheral peripheral, ushort psm, string localFilePath, string? remoteFileName = null, bool secure = false, L2CapTransferOptions? options = null);
    static IObservable<TransferProgress> DownloadFileWithProgress(this IPeripheral peripheral, ushort psm, string remoteFileName, string localFilePath, bool secure = false, L2CapTransferOptions? options = null);

    // Awaitable OpenL2CapChannel that throws NotSupportedException instead of returning Empty
    static Task<L2CapChannel> OpenL2CapChannelAsync(this IPeripheral peripheral, ushort psm, bool secure = false, CancellationToken cancellationToken = default);
}
```

### L2CAP File Transfer — channel level (L2CapFileTransferExtensions)

Use these to run several transfers over one open channel, or to serve the other side of the protocol.
Same type on both peers, so these work identically from client and hosting code.

```csharp
public static class L2CapFileTransferExtensions
{
    // ---- initiator ----
    static Task<L2CapTransferResult> UploadFile(this L2CapChannel channel, string localFilePath, string? remoteFileName = null, Action<TransferProgress>? onProgress = null, L2CapTransferOptions? options = null, CancellationToken cancellationToken = default);
    static Task<L2CapTransferResult> UploadFile(this L2CapChannel channel, Stream source, string remoteFileName, long length, Action<TransferProgress>? onProgress = null, L2CapTransferOptions? options = null, CancellationToken cancellationToken = default);
    static Task<L2CapTransferResult> DownloadFile(this L2CapChannel channel, string remoteFileName, string localFilePath, Action<TransferProgress>? onProgress = null, L2CapTransferOptions? options = null, CancellationToken cancellationToken = default);
    static Task<L2CapTransferResult> DownloadFile(this L2CapChannel channel, string remoteFileName, Stream destination, Action<TransferProgress>? onProgress = null, L2CapTransferOptions? options = null, CancellationToken cancellationToken = default);

    static IObservable<TransferProgress> UploadFileWithProgress(this L2CapChannel channel, string localFilePath, string? remoteFileName = null, L2CapTransferOptions? options = null);
    static IObservable<TransferProgress> DownloadFileWithProgress(this L2CapChannel channel, string remoteFileName, string localFilePath, L2CapTransferOptions? options = null);

    // ---- responder ---- (null when the peer closed the channel)
    static Task<L2CapFileRequest?> ReadFileRequest(this L2CapChannel channel, L2CapTransferOptions? options = null, CancellationToken cancellationToken = default);
}
```

Transfers on a channel are **sequential** — run one at a time, and do not subscribe to
`DataReceived` yourself while one is in flight (the helpers own the read side for the duration).

### L2CapFileRequest (class, namespace `Shiny.BluetoothLE`)

The serving side of a request. Exactly one accept/reject call is required per request.

```csharp
public sealed class L2CapFileRequest
{
    L2CapTransferType Type { get; }          // Upload = peer is sending you a file; Download = peer wants one
    string FileName { get; }                 // untrusted - it came off the wire, validate before using as a path
    long Size { get; }                       // bytes the peer will send; 0 for a download request
    string PeerIdentifier { get; }
    ushort Psm { get; }
    bool IsAnswered { get; }

    Task<L2CapTransferResult> AcceptUpload(string localFilePath, Action<TransferProgress>? onProgress = null, CancellationToken ct = default);
    Task<L2CapTransferResult> AcceptUpload(Stream destination, Action<TransferProgress>? onProgress = null, CancellationToken ct = default);
    Task<L2CapTransferResult> AcceptDownload(string localFilePath, Action<TransferProgress>? onProgress = null, CancellationToken ct = default);
    Task<L2CapTransferResult> AcceptDownload(Stream source, long length, Action<TransferProgress>? onProgress = null, CancellationToken ct = default);
    Task Reject(L2CapTransferError error = L2CapTransferError.NotPermitted, string? message = null, CancellationToken ct = default);
}
```

### L2CapTransferOptions / L2CapTransferResult / L2CapTransferException

```csharp
public record L2CapTransferOptions
{
    static L2CapTransferOptions Default { get; }
    int BufferSize { get; init; }            // default 4096
    TimeSpan ProgressInterval { get; init; } // default 2s; a completion event always fires regardless
    TimeSpan IdleTimeout { get; init; }      // default 30s; Timeout.InfiniteTimeSpan to wait forever
}

public record L2CapTransferResult(
    L2CapTransferType Type,                  // Upload | Download, as named by the initiator - both peers agree
    string FileName,
    long BytesTransferred,
    TimeSpan Elapsed
)
{
    long BytesPerSecond { get; }             // average across the whole transfer
}

public class L2CapTransferException : BleException
{
    L2CapTransferError Error { get; }        // Unknown | NotFound | NotPermitted | TooLarge | IoError | ProtocolError | Cancelled
}
```

Refusals (`Reject`) leave the channel usable for the next request. A transfer that fails mid-body does
not — the peer's remaining bytes are still inbound, so the channel is marked faulted and further
transfers throw `ProtocolError`; close it and open a new one. A failed download deletes the partial
local file.

### Raw L2CAP streaming (L2CapChannelExtensions)

The protocol-less primitive: pushes bytes with progress and no handshake, so the receiver must already
know the length and framing. Prefer `UploadFile` unless talking to a non-Shiny peer.

```csharp
public static class L2CapChannelExtensions
{
    // Send a file by path. Length is read from the file and used as BytesToTransfer.
    static Task SendFile(
        this L2CapChannel channel,
        string filePath,
        int bufferSize = 4096,
        Action<TransferProgress>? onProgress = null,
        CancellationToken cancellationToken = default
    );

    // Send an arbitrary stream. Pass totalBytes to enable percent-complete and ETA.
    static Task SendFile(
        this L2CapChannel channel,
        Stream source,
        long? totalBytes = null,
        int bufferSize = 4096,
        Action<TransferProgress>? onProgress = null,
        CancellationToken cancellationToken = default
    );
}
```

Progress emission cadence matches the HTTP extension: every ~2 seconds (BPS computed from bytes sent in that window) plus a final emission on completion with `BytesPerSecond = 0` and `BytesTransferred = BytesToTransfer`.

### TransferProgress (record, namespace `Shiny.BluetoothLE`)

```csharp
public record TransferProgress(
    long BytesPerSecond,
    long? BytesToTransfer,        // null when length is unknown
    long BytesTransferred
)
{
    public static TransferProgress Empty { get; }
    public bool IsDeterministic { get; }                // BytesToTransfer != null
    public double PercentComplete { get; }              // 0.0–1.0, or -1 when not deterministic
    public TimeSpan EstimatedTimeRemaining { get; }     // Zero when unknown
}
```

> **Note**: `Shiny.BluetoothLE.TransferProgress` and `Shiny.Net.Http.TransferProgress` are intentionally identical in shape so the two libraries share a mental model. If both packages are referenced in the same compilation, use a file-level `using` or fully-qualified name to disambiguate.

---

## Standard UUIDs

```csharp
public static class StandardUuids
{
    public const string DeviceInformationServiceUuid = "180A";
    public static (string ServiceUuid, string CharacteristicUuid) HeartRateMeasurementSensor => ("180D", "2A37");
    public static (string ServiceUuid, string CharacteristicUuid) BatteryService => ("180F", "2A19");
}
```

---

## Usage Examples

### Basic Scanning

```csharp
// Inject IBleManager via constructor
public class MyViewModel(IBleManager bleManager)
{
    IDisposable? scanSub;

    public void StartScan()
    {
        scanSub = bleManager
            .Scan(new ScanConfig("180D")) // Filter by heart rate service
            .Subscribe(result =>
            {
                var name = result.Peripheral.Name ?? result.AdvertisementData.LocalName;
                var rssi = result.Rssi;
                Console.WriteLine($"Found: {name} RSSI: {rssi}");
            });
    }

    public void StopScan()
    {
        scanSub?.Dispose();
        // OR: bleManager.StopScan();
    }
}
```

### Managed Scan (MVVM-Friendly)

```csharp
public class ScanViewModel : IDisposable
{
    readonly IManagedScan scanner;

    public ScanViewModel(IBleManager bleManager)
    {
        scanner = bleManager.CreateManagedScanner();
    }

    // Bind to this in XAML/MAUI - it is INotifyCollectionChanged
    public INotifyReadOnlyCollection<ManagedScanResult> Peripherals => scanner.Peripherals;

    public async Task StartScan()
    {
        await scanner.Start(
            scanConfig: new ScanConfig("180D"),
            bufferTime: TimeSpan.FromSeconds(2),
            clearTime: TimeSpan.FromSeconds(10) // Remove stale peripherals after 10s
        );
    }

    public void StopScan() => scanner.Stop();
    public void Dispose() => scanner.Dispose();
}
```

### Connecting and Reading a Characteristic

```csharp
public async Task ReadBatteryLevel(IPeripheral peripheral)
{
    // Connect with default 30s timeout
    await peripheral.ConnectAsync();

    try
    {
        // Read a characteristic (Battery Level - heart rate measurement 0x2A37 is notify-only, use HeartRateSensor())
        var result = await peripheral.ReadCharacteristicAsync("180F", "2A19");
        var battery = result.Data![0];
        Console.WriteLine($"Battery: {battery}%");
    }
    finally
    {
        // Always disconnect when done
        await peripheral.DisconnectAsync();
    }
}
```

### Subscribing to Notifications

```csharp
public IDisposable SubscribeToHeartRate(IPeripheral peripheral)
{
    return peripheral
        .NotifyCharacteristic("180D", "2A37")
        .Subscribe(result =>
        {
            if (result.Data != null)
            {
                var heartRate = result.Data[0];
                Console.WriteLine($"Heart rate: {heartRate}");
            }
        });
}
```

### Writing to a Characteristic

```csharp
public async Task WriteValue(IPeripheral peripheral)
{
    var data = new byte[] { 0x01, 0x02, 0x03 };

    // Write with response (default)
    await peripheral.WriteCharacteristicAsync("service-uuid", "char-uuid", data);

    // Write without response
    await peripheral.WriteCharacteristicAsync("service-uuid", "char-uuid", data, withResponse: false);
}
```

### Writing a Large Blob

```csharp
public void WriteLargeData(IPeripheral peripheral, Stream dataStream)
{
    peripheral
        .WriteCharacteristicBlob("service-uuid", "char-uuid", dataStream)
        .Subscribe(segment =>
        {
            var progress = (double)segment.Position / segment.TotalLength * 100;
            Console.WriteLine($"Progress: {progress:F1}%");
        });
}
```

### Writing and Receiving Framed Messages

```csharp
public async Task<Reply> SendCommand(IPeripheral peripheral, Command command, CancellationToken ct)
{
    // subscribe before writing - the reply comes back as notifications
    var reply = peripheral
        .NotifyCharacteristicMessages("service-uuid", "command-uuid")
        .Take(1)
        .ToTask(ct);

    await peripheral.WriteCharacteristicMessageAsync(
        "service-uuid",
        "command-uuid",
        JsonSerializer.SerializeToUtf8Bytes(command, AppJsonContext.Default.Command),
        cancellationToken: ct
    );

    return JsonSerializer.Deserialize(await reply, AppJsonContext.Default.Reply)!;
}
```

### Downloading Over a Ticketed L2CAP Channel

```csharp
public async Task Download(IPeripheral peripheral, ushort psm, string token, string localPath, CancellationToken ct)
{
    try
    {
        await using var stream = await peripheral.OpenL2CapTicketChannel(psm, token, cancellationToken: ct);
        await using var file = File.Create(localPath);
        await stream.CopyToAsync(file, ct);
    }
    catch (L2CapTicketException ex) when (ex.Status == L2CapTicketStatus.UnknownTicket)
    {
        // the ticket expired before the channel opened - ask the host for a new one
    }
}
```

### Feature Detection and MTU Request

```csharp
public async Task NegotiateMtu(IPeripheral peripheral)
{
    // 512 is the requested ATT MTU (works on Android; other platforms return the current value).
    // The result is the usable PAYLOAD - a granted 512 comes back as 509.
    var payloadSize = await peripheral.TryRequestMtuAsync(512);
    Console.WriteLine($"Usable payload: {payloadSize} bytes");

    // Fragment to this value directly. Subtracting the 3-byte ATT header here would
    // remove it a second time; feeding it to an API that wants an ATT MTU overshoots by 3.
    var chunk = new byte[payloadSize];
}
```

### Pairing

```csharp
public async Task PairDevice(IPeripheral peripheral)
{
    if (peripheral.IsPairingRequestsAvailable())
    {
        var pairingStatus = peripheral.TryGetPairingStatus();
        if (pairingStatus == PairingState.NotPaired)
        {
            var paired = await peripheral
                .TryPairingRequest()
                .ToTask();

            Console.WriteLine(paired == true ? "Paired" : "Pairing failed or not supported");
        }
    }
}
```

### Reliable Write Transaction

```csharp
public void ReliableWrite(IPeripheral peripheral)
{
    var transaction = peripheral.TryBeginTransaction();
    if (transaction != null)
    {
        using (transaction)
        {
            transaction
                .Write(peripheral, "service-uuid", "char-uuid-1", new byte[] { 0x01 })
                .SelectMany(_ => transaction.Write(peripheral, "service-uuid", "char-uuid-2", new byte[] { 0x02 }))
                .SelectMany(_ => transaction.Commit())
                .Subscribe(
                    _ => Console.WriteLine("Transaction committed"),
                    ex =>
                    {
                        transaction.Abort();
                        Console.WriteLine($"Transaction failed: {ex.Message}");
                    }
                );
        }
    }
}
```

### Reading Device Information

```csharp
public async Task ReadDeviceInfo(IPeripheral peripheral)
{
    var info = await peripheral.ReadDeviceInformationAsync();
    Console.WriteLine($"Manufacturer: {info.ManufacturerName}");
    Console.WriteLine($"Model: {info.ModelNumber}");
    Console.WriteLine($"Firmware: {info.FirmwareRevision}");
}
```

### Scanning for a Specific Peripheral

```csharp
// Find a peripheral by name
var peripheral = await bleManager
    .ScanUntilPeripheralFound("MyDevice")
    .ToTask();

// Find first peripheral with a specific service
var peripheral2 = await bleManager
    .ScanUntilFirstPeripheralFound("180D")
    .ToTask();

// Scan for unique peripherals only
bleManager
    .ScanForUniquePeripherals()
    .Subscribe(p => Console.WriteLine($"New peripheral: {p.Name}"));
```

---

## Troubleshooting

### Common Issues

1. **Scan returns no results**
   - Verify `RequestAccess()` returns `AccessState.Available`.
   - On Android, ensure location permissions and Bluetooth permissions are granted.
   - On iOS, ensure `NSBluetoothAlwaysUsageDescription` is set in `Info.plist`.
   - Check that the BLE adapter is enabled on the device.
   - On Apple platforms before 5.6, a `Scan()` issued before the `CBCentralManager` finished powering on was silently discarded by CoreBluetooth and the observable never emitted, with `IsScanning` still reporting `true`. Upgrade, or await `RequestAccessAsync()` before subscribing.

2. **Connection times out**
   - The default timeout for `ConnectAsync` is 30 seconds. Increase via the `timeout` parameter.
   - Set `ConnectionConfig.AutoConnect = false` for faster initial connections (disables auto-reconnect - you reconnect yourself).
   - On Android, use `AndroidConnectionConfig` to set `GattConnectionPriority.High`.

3. **GATT operations fail with BleOperationException**
   - Check the `GattStatusCode` for platform-specific error details.
   - Ensure the peripheral is still connected before performing operations.
   - Some characteristics require bonding/pairing first.

4. **Notifications stop after disconnection**
   - `NotifyCharacteristic()` will attempt to auto-reconnect if the observable is kept alive.
   - Make sure not to dispose the subscription if you want reconnection behavior.

5. **Peripheral never comes back after going out of range / being powered off**
   - Connect with `AutoConnect: true` (the default) - `Connect(new ConnectionConfig(AutoConnect: false))` means nothing reconnects it for you.
   - An earlier `CancelConnection()` is final: it disposes the auto-reconnect, so call `Connect()` again to re-arm it.
   - Per-connection setup does not replay itself - redo MTU requests, handshakes, and config reads from `WhenConnected()`.

6. **Only one scan at a time**
   - `IBleManager.Scan()` only allows one active scan. Dispose the previous scan or call `StopScan()` before starting a new one.
   - Check `IsScanning` before starting a scan.

7. **iOS background scanning**
   - You MUST provide `ServiceUuids` in `ScanConfig` for background scanning on iOS.
   - Set a `RestoreIdentifier` in `AppleBleConfiguration` for state restoration.
   - Register an `IBleDelegate` for background event handling.

8. **MTU negotiation returns same value**
   - MTU requests are only supported on Android (`ICanRequestMtu`). On iOS/Windows, the OS handles MTU negotiation automatically.
   - Use `CanRequestMtu()` to check support, or `TryRequestMtu()` which gracefully falls back.

9. **Framed messages never arrive**
   - The peripheral must frame too (`NotifyMessage` and a `BleMessageReassembler`). Against a plain characteristic `NotifyCharacteristicMessages` treats the first byte as a header and discards most messages.
   - Subscribe with `NotifyCharacteristicMessages` *before* `WriteCharacteristicMessageAsync` when the reply is a notification.
   - A message larger than `maxMessageBytes` (default 64 KB) is dropped without an error - raise it.

10. **`OpenL2CapTicketChannel` throws `L2CapTicketException`**
    - `UnknownTicket` - the ticket expired or was released on the host; request the transfer again for a fresh token.
    - `AlreadyClaimed` - tokens are single use; do not retry with the same one.
    - A connect failure *before* the handshake usually means `secure` does not match the host broker's `Secure` setting.
