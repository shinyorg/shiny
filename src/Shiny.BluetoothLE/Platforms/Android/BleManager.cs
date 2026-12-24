using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Reactive.Threading.Tasks;
using System.Threading;
using System.Threading.Tasks;
using Android;
using Android.Bluetooth;
using Android.Bluetooth.LE;
using Android.Content;
using Android.OS;
using Android.Runtime;
using Microsoft.Extensions.Logging;
using Shiny.BluetoothLE.Intrastructure;
using SR = Android.Bluetooth.LE.ScanResult;
using Shiny.BluetoothLE.Infrastructure;

namespace Shiny.BluetoothLE;


public partial class BleManager : ScanCallback, INativeBleManager, IShinyStartupTask
{
    public const string BroadcastReceiverName = "org.shiny.bluetoothle.ShinyBleCentralBroadcastReceiver";

    readonly AndroidPlatform platform;    
    readonly IServiceProvider services;
    readonly IOperationQueue operations;
    readonly ILogger<IBleManager> logger;
    readonly ILogger<IPeripheral> peripheralLogger;

    public BleManager(
        AndroidPlatform platform,
        IServiceProvider services,
        IOperationQueue operations,
        ILogger<IBleManager> logger,
        ILogger<IPeripheral> peripheralLogger
    )
    {
        this.platform = platform;
        this.services = services;
        this.operations = operations;
        this.logger = logger;
        this.peripheralLogger = peripheralLogger;

        this.Native = platform.GetSystemService<BluetoothManager>(Context.BluetoothService);
    }


    public AccessState CurrentAccess
    {
        get
        {
            var perms = GetPlatformPermissions();
            var states = perms.Select(this.platform.GetCurrentPermissionStatus);
            if (states.Any(x => x == AccessState.Denied))
                return AccessState.Denied;

            if (states.Any(x => x == AccessState.Unknown))
                return AccessState.Unknown;

            // permissions alone say nothing about whether the adapter is on (issue #1664)
            return this.Native.GetAccessState();
        }
    }

    public bool IsScanning { get; private set; }
    public BluetoothManager Native { get; private set; }
    object? INativeBleManager.NativeObject => this.Native;

    // the BluetoothManager exists from construction, so there is never a load to report
    public event EventHandler<object>? NativeObjectLoaded;


    /// <summary>
    /// Uses a <c>BluetoothManager</c> supplied by the caller instead of the system service Shiny resolves. Only
    /// before the manager is used - it throws once a scan has started or a peripheral is known.
    /// <b>Advanced - only with deep knowledge of the platform Bluetooth stack.</b> Shiny assumes it owns the native
    /// object, and one configured differently can silently break scanning, connections and delegates.
    /// </summary>
    /// <param name="manager">The manager to use.</param>
    public void SetNative(BluetoothManager manager)
    {
        ArgumentNullException.ThrowIfNull(manager);
        if (this.IsScanning || !this.peripherals.IsEmpty)
            throw new InvalidOperationException("The BluetoothManager is already in use - it can only be set before the first scan or peripheral");

        this.Native = manager;
        this.logger.LogWarning("BluetoothManager was set externally - Shiny no longer controls how it was obtained");
        try
        {
            this.NativeObjectLoaded?.Invoke(this, manager);
        }
        catch (Exception ex)
        {
            this.logger.LogWarning(ex, "A NativeObjectLoaded handler threw");
        }
    }


    Task INativeBleManager.SetNativeObjectAsync(object native, CancellationToken cancelToken)
    {
        if (native is not BluetoothManager manager)
            throw new ArgumentException($"Expected a BluetoothManager, got {native?.GetType().FullName ?? "null"}", nameof(native));

        this.SetNative(manager);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Whether the adapter is actually on. ConnectGatt below this either returns null or produces a
    /// client that never connects, so the peripheral parks the request instead (issue #1652).
    /// </summary>
    internal bool IsAdapterAvailable => this.Native.Adapter?.IsEnabled ?? false;


    public IObservable<(Peripheral Peripheral, Intent Intent)> PeripheralIntents => this.peripheralEventSubj;
    readonly Subject<(Peripheral Peripheral, Intent Intent)> peripheralEventSubj = new();


    static T? GetParcel<T>(Intent intent, string name) where T : Java.Lang.Object
    {
        Java.Lang.Object? result;
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            var javaCls = Java.Lang.Class.FromType(typeof(T));
            if (javaCls == null)
                throw new InvalidOperationException("Invalid java type");

            result = intent.GetParcelableExtra(name, javaCls);
            return (T)result;
        }

        result = intent.GetParcelableExtra(name);
        return (T)result;
    }

    public void Start()
    {
        ShinyBleBroadcastReceiver.Process = async intent =>
        {
            if (intent?.Action == Intent.ActionBootCompleted || intent?.Action == null)
                return;

            var device = GetParcel<BluetoothDevice>(intent, BluetoothDevice.ExtraDevice);
            var peripheral = device == null ? null : this.GetPeripheralForBroadcast(device);
            if (peripheral != null)
            {

                switch (intent.Action)
                {
                    case BluetoothDevice.ActionAclConnected:
                    case BluetoothDevice.ActionAclDisconnected:
                        // bg state
                        await this.services
                            .RunDelegates<IBleDelegate>(
                                x => x.OnPeripheralStateChanged(peripheral),
                                this.logger
                            )
                            .ConfigureAwait(false);
                        break;

                    default:
                        //    public override IObservable<BleException> WhenConnectionFailed() => this.Context.ConnectionFailed;

                        //    public override IObservable<string> WhenNameUpdated() => this.Context
                        //        .ManagerContext
                        //        .ListenForMe(BluetoothDevice.ActionNameChanged, this)
                        //        .Select(_ => this.Name);
                        this.peripheralEventSubj.OnNext((peripheral, intent));
                        break;
                }
            }
        };

        // not exported: these are all protected system broadcasts, which Android delivers to a non-exported
        // receiver - exported, any app could feed it a spoofed device
        this.platform.RegisterBroadcastReceiver<ShinyBleBroadcastReceiver>(
            false,
            BluetoothDevice.ActionNameChanged,
            BluetoothDevice.ActionBondStateChanged,
            BluetoothDevice.ActionPairingRequest,
            BluetoothDevice.ActionAclConnected,
            BluetoothDevice.ActionAclDisconnected,
            Intent.ActionBootCompleted
        );
        ShinyBleAdapterStateBroadcastReceiver.Process = async intent =>
        {
            if (intent?.Action != BluetoothAdapter.ActionStateChanged)
                return;

            var newState = (State)intent.GetIntExtra(BluetoothAdapter.ExtraState, -1);
            if (newState == State.On || newState == State.Off)
            {
                var status = newState == State.On
                    ? AccessState.Available
                    : AccessState.Disabled;

                // Ahead of the delegates on purpose - a consumer handling OnAdapterStateChanged
                // should see peripheral state that already agrees with the adapter (issue #1652).
                this.OnAdapterStateChanged(newState == State.On);

                await this.services
                    .RunDelegates<IBleDelegate>(
                        del => del.OnAdapterStateChanged(status),
                        this.logger
                    )
                    .ConfigureAwait(false);
            }
        };

        this.platform.RegisterBroadcastReceiver<ShinyBleAdapterStateBroadcastReceiver>(
            true,
            BluetoothAdapter.ActionStateChanged,
            Intent.ActionBootCompleted
        );
    }

    public IObservable<AccessState> RequestAccess() => ObservableTask.FromAsync(async ct =>
    {
        var versionPermissions = GetPlatformPermissions();

        if (!versionPermissions.All(x => this.platform.IsInManifest(x)))
            return AccessState.NotSetup;

        var results = await this.platform
            .RequestPermissions(ct, versionPermissions)
            .ConfigureAwait(false);

        return results.IsSuccess()
            ? this.Native.GetAccessState() // now look at the actual device state
            : AccessState.Denied;
    });


    readonly Subject<(SR? Native, ScanFailure? Failure)> scanSubj = new();
    public IObservable<ScanResult> Scan(ScanConfig? config = null) => Observable.Create<ScanResult>(ob =>
    {
        if (this.IsScanning)
            throw new InvalidOperationException("There is already an active scan");

        // BluetoothLeScanner is null while the adapter is off. StartScan used to set IsScanning and then throw a
        // NullReferenceException out of Subscribe, which skips the dispose below - IsScanning stayed true and
        // every later Scan() threw "There is already an active scan".
        if (this.Native.Adapter?.BluetoothLeScanner == null)
            throw new BleException("Bluetooth is not available - the adapter is off or missing");

        this.Clear();

        var disp = this.scanSubj.Subscribe(x =>
        {
            if (x.Failure == null)
            {
                if (x.Native != null)
                {
                    ob.OnNext(this.FromNative(x.Native));
                }
            }
            else
            {
                ob.OnError(new InvalidOperationException("Scan Error: " + x.Failure));
            }
        });
        try
        {
            this.StartScan(config);
        }
        catch
        {
            this.IsScanning = false;
            disp.Dispose();
            throw;
        }

        return () =>
        {
            this.StopScan();
            disp?.Dispose();
        };
    });


    public void StopScan()
    {
        // Cleared here rather than only in the scan subscription's dispose - a direct StopScan
        // used to leave the flag set, and every later Scan() threw "There is already an active
        // scan" for the life of the process (issue #1653).
        this.IsScanning = false;
        this.Native.Adapter?.BluetoothLeScanner?.StopScan(this);
    }

    public IEnumerable<IPeripheral> GetConnectedPeripherals()
        => this.peripherals.Where(x => x.Value.Status == ConnectionState.Connected).Select(x => x.Value);

    public IPeripheral? GetKnownPeripheral(string peripheralUuid)
    {
        var cached = this.peripherals.Values.FirstOrDefault(x => x.Uuid.Equals(peripheralUuid, StringComparison.InvariantCultureIgnoreCase));
        if (cached != null)
            return cached;

        // Ask the adapter for the device so callers can reconnect by identifier after a process
        // restart without burning battery on a scan, matching what Apple does with
        // RetrievePeripheralsWithIdentifiers. Android offers no "has the OS seen this device"
        // query for unbonded LE devices, so any identifier this platform could have produced
        // resolves here; one that is not actually reachable fails at connect instead.
        var address = Peripheral.GetAddress(peripheralUuid);
        if (address == null)
            return null;

        var native = this.Native.Adapter?.GetRemoteDevice(address);
        return native == null ? null : this.GetPeripheral(native);
    }

    public override void OnScanResult([GeneratedEnum] ScanCallbackType callbackType, SR? result)
        => this.scanSubj.OnNext((result, null));

    public override void OnScanFailed([GeneratedEnum] ScanFailure errorCode)
        => this.scanSubj.OnNext((null, errorCode));        

    public override void OnBatchScanResults(IList<SR>? results)
    {
        if (results == null)
            return;

        foreach (var result in results)
            this.scanSubj.OnNext((result, null));
    }


    void OnAdapterStateChanged(bool available)
    {
        foreach (var peripheral in this.peripherals.Values)
        {
            try
            {
                if (available)
                    peripheral.OnAdapterAvailable();
                else
                    peripheral.OnAdapterUnavailable();
            }
            catch (Exception ex)
            {
                this.logger.LogWarning(ex, "Error applying adapter state to peripheral {Uuid}", peripheral.Uuid);
            }
        }
    }


    readonly ConcurrentDictionary<string, Peripheral> peripherals = new();

    // Peripherals a new scan evicted from the dictionary. The app may still hold one, and minting a second wrapper
    // for the same device split it in two: GATT callbacks, bond/pairing intents and adapter hooks reached one
    // wrapper while the app's IPeripheral was the other. Weak, so a wrapper nobody holds is still collected.
    readonly ConcurrentDictionary<string, WeakReference<Peripheral>> evicted = new();

    // A wrapper the app held through an eviction and connects again, without a scan result or lookup reviving it,
    // goes back in the dictionary - left out, GetConnectedPeripherals omitted it and adapter-off skipped its
    // OnAdapterUnavailable, so on Samsung it stayed "Connected" with a dead GATT
    internal void Track(Peripheral peripheral)
    {
        var address = peripheral.Native.Address;
        if (address == null)
            return;

        this.evicted.TryRemove(address, out _);
        this.peripherals.TryAdd(address, peripheral);
    }


    // The receiver hears ACL, bond, pairing and name broadcasts for every Bluetooth device - headphones and cars
    // included. Only a device this manager already wraps, or an LE-only one, is a BLE peripheral worth reporting;
    // the rest used to fire IBleDelegate with a classic device and fill the peripheral cache with them.
    Peripheral? GetPeripheralForBroadcast(BluetoothDevice device)
    {
        var address = device.Address;
        if (address == null)
            return null;

        if (this.peripherals.TryGetValue(address, out var known))
            return known;

        var held = this.evicted.TryGetValue(address, out var weak) && weak.TryGetTarget(out _);
        if (held || device.Type == BluetoothDeviceType.Le)
            return this.GetPeripheral(device);

        return null;
    }


    Peripheral GetPeripheral(BluetoothDevice device) => this.peripherals.GetOrAdd(
        device.Address!,
        address => this.evicted.TryRemove(address, out var weak) && weak.TryGetTarget(out var held)
            ? held
            : new Peripheral(this, this.platform, device, this.operations, this.peripheralLogger)
    );


    protected ScanResult FromNative(SR native)
    {
        var peripheral = this.GetPeripheral(native.Device!);
        var ad = new AdvertisementData(native);
        return new ScanResult(peripheral, native.Rssi, ad);
    }


    void StartScan(ScanConfig? config)
    {
        AndroidScanConfig cfg;
        if (config == null)
            cfg = new();
        else if (config is AndroidScanConfig cfg1)
            cfg = cfg1;
        else
            cfg = new AndroidScanConfig(ServiceUuids: config.ServiceUuids);

        var builder = new ScanSettings.Builder();
        builder.SetScanMode(cfg.ScanMode);

        var scanFilters = new List<ScanFilter>();
        if (cfg.ServiceUuids.Length > 0)
        {
            foreach (var uuid in cfg.ServiceUuids)
            {
                var fullUuid = Utils.ToUuidType(uuid);
                var parcel = new ParcelUuid(fullUuid);
                scanFilters.Add(new ScanFilter.Builder()
                    .SetServiceUuid(parcel)!
                    .Build()!
                );
            }
        }

        foreach (var md in cfg.ManufacturerData)
        {
            scanFilters.Add(new ScanFilter.Builder()
                .SetManufacturerData(md.CompanyId, md.DataPrefix)!
                .Build()!
            );
        }

        if (cfg.UseScanBatching && this.Native.Adapter!.IsOffloadedScanBatchingSupported)
            builder.SetReportDelay(100);

        // Discover Bluetooth 5 extended advertisements automatically.  setLegacy(false) on its
        // own suppresses legacy advertisements on most chipsets (hiding nearly every device),
        // so we pair it with all-PHY scanning, which reports BOTH legacy and extended.  We only
        // do this when the chipset actually supports LE extended advertising; otherwise we leave
        // Android's default legacy scan in place so legacy advertisements are never suppressed.
        if (OperatingSystem.IsAndroidVersionAtLeast(26) &&
            cfg.IncludeExtendedAdvertisements &&
            this.Native.Adapter!.IsLeExtendedAdvertisingSupported)
        {
            builder.SetLegacy(false);

            // ScanSettings.PHY_LE_ALL_SUPPORTED (255) - the SetPhy binding takes BluetoothPhy
            // which has no all-supported member, so pass the native constant value directly.
            builder.SetPhy((Android.Bluetooth.BluetoothPhy)255);
        }

        this.IsScanning = true;
        this.Native.Adapter!.BluetoothLeScanner!.StartScan(
            scanFilters,
            builder.Build(),
            this
        );
    }


    void Clear()
    {
        // wrappers nobody holds any more are gone for good
        this.evicted
            .Where(x => !x.Value.TryGetTarget(out _))
            .ToList()
            .ForEach(x => this.evicted.TryRemove(x.Key, out _));

        this.peripherals
            .Where(x =>
                x.Value.Status != ConnectionState.Connected &&
                x.Value.Status != ConnectionState.Connecting &&
                !x.Value.IsAwaitingReconnect
            )
            .ToList()
            .ForEach(x =>
            {
                if (this.peripherals.TryRemove(x.Key, out var removed))
                    this.evicted[x.Key] = new WeakReference<Peripheral>(removed);
            });
    }


    static string[] GetPlatformPermissions()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(31))
        {
            return new[]
            {
                Manifest.Permission.BluetoothScan,
                Manifest.Permission.BluetoothConnect
            };
        }
        return new[]
        {
            Manifest.Permission.Bluetooth,
            Manifest.Permission.BluetoothAdmin,
            Manifest.Permission.AccessFineLocation
        };
    }
}
