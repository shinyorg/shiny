using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using CoreBluetooth;
using Foundation;
using Shiny.BluetoothLE.Intrastructure;

namespace Shiny.BluetoothLE;


public class BleManager : CBCentralManagerDelegate, INativeBleManager
{
    readonly IServiceProvider services;
    readonly IOperationQueue operations;
    readonly ILogger logger;
    readonly ILogger<Peripheral> peripheralLogger;
    readonly AppleBleConfiguration config;

    public BleManager(
        AppleBleConfiguration config,
        IServiceProvider services,
        IOperationQueue operations,
        ILogger<BleManager> logger,
        ILogger<Peripheral> peripheralLogger
    )
    {
        this.config = config;
        this.operations = operations;
        this.services = services; 
        this.logger = logger;
        this.peripheralLogger = peripheralLogger;
    }

    public bool IsScanning { get; private set; }

    /// <summary>What each peripheral's connect reads its <c>PeripheralConnectionOptions</c> from.</summary>
    internal AppleBleConfiguration Configuration => this.config;


    CBCentralManager? manager;
    readonly object managerLock = new();

    // the field, not Manager - reading it from an inspector must not create the manager (and its permission prompt)
    object? INativeBleManager.NativeObject => this.manager;
    public event EventHandler<object>? NativeObjectLoaded;

    void RaiseNativeObjectLoaded(object native)
    {
        // a diagnostics subscriber must never break the call that created the manager
        try
        {
            this.NativeObjectLoaded?.Invoke(this, native);
        }
        catch (Exception ex)
        {
            this.logger.LogWarning(ex, "A NativeObjectLoaded handler threw");
        }
    }

    /// <summary>
    /// Uses a <c>CBCentralManager</c> created by the caller instead of the one Shiny would create, and makes this
    /// manager its delegate. Only before Bluetooth is first used - it throws once the manager exists.  With an <see cref="IBleDelegate"/> registered, create it with a restore identifier or background restoration is lost.
    /// <b>Advanced - only with deep knowledge of the platform Bluetooth stack.</b> Shiny assumes it owns the native
    /// object, and one configured differently can silently break scanning, connections and delegates.
    /// </summary>
    /// <param name="manager">The central to use.</param>
    public void SetManager(CBCentralManager manager)
    {
        ArgumentNullException.ThrowIfNull(manager);
        lock (this.managerLock)
        {
            if (this.manager != null)
                throw new InvalidOperationException("The CBCentralManager has already been created - it can only be set before Bluetooth is first used");

            manager.Delegate = this;
            this.manager = manager;
        }
        this.logger.LogWarning("CBCentralManager was set externally - Shiny no longer controls how it was configured");
        this.RaiseNativeObjectLoaded(manager);
    }


    Task INativeBleManager.SetNativeObjectAsync(object native, CancellationToken cancelToken)
    {
        if (native is not CBCentralManager central)
            throw new ArgumentException($"Expected a CBCentralManager, got {native?.GetType().FullName ?? "null"}", nameof(native));

        this.SetManager(central);
        return Task.CompletedTask;
    }


    public CBCentralManager Manager
    {
        get
        {
            if (this.manager != null)
                return this.manager;

            CBCentralManager created;
            lock (this.managerLock)
            {
                if (this.manager != null)
                    return this.manager;

                if (!AppleExtensions.HasPlistValue("NSBluetoothPeripheralUsageDescription"))
                    this.logger.MissingIosPermission("NSBluetoothPeripheralUsageDescription");

                if (!AppleExtensions.HasPlistValue("NSBluetoothAlwaysUsageDescription", 13))
                    this.logger.MissingIosPermission("NSBluetoothAlwaysUsageDescription");

                var background = this.services.GetService(typeof(IBleDelegate)) != null;
                if (!background)
                {
                    this.manager = new CBCentralManager(this, this.config.DispatchQueue);
                    this.manager.Delegate = this;
                }
                else
                {
                    var opts = new CBCentralInitOptions
                    {
                        ShowPowerAlert = this.config.ShowPowerAlert,
                        RestoreIdentifier = this.config.RestoreIdentifier ?? "shinyble"
                    };

                    this.manager = new CBCentralManager(this, this.config.DispatchQueue, opts);
                    this.manager.Delegate = this;
                }
                created = this.manager!;
            }
            this.RaiseNativeObjectLoaded(created);
            return created;
        }
    }


    /// <summary>
    /// Whether the central is actually powered on. Connect calls below this are silent no-ops, so
    /// the peripheral parks them instead of issuing them (issue #1652).
    /// </summary>
    internal bool IsAdapterAvailable => this.Manager.State == CBManagerState.PoweredOn;


    public AccessState CurrentAccess => CBCentralManager.Authorization switch
    {
        CBManagerAuthorization.NotDetermined => AccessState.Unknown,
        CBManagerAuthorization.Restricted => AccessState.Restricted,
        CBManagerAuthorization.Denied => AccessState.Denied,
        CBManagerAuthorization.AllowedAlways => this.Manager.State.FromNative()
    };


    public IObservable<AccessState> RequestAccess() => Observable.Create<AccessState>(ob =>
    {
        IDisposable? disp = null;
        if (this.Manager.State.IsUnknown())
        {
            disp = this.stateUpdatedSubj.Subscribe(x => ob.Respond(x));
        }
        else
        {
            ob.Respond(this.Manager.State.FromNative());
        }
        return () => disp?.Dispose();
    });


    public IPeripheral? GetKnownPeripheral(string peripheralUuid)
    {
        var cached = this.peripherals.Values.FirstOrDefault(x => x.Uuid.Equals(peripheralUuid, StringComparison.InvariantCultureIgnoreCase));
        if (cached != null)
            return cached;

        // Ask CoreBluetooth for an already-known peripheral so callers can reconnect
        // by UUID after a process restart without burning battery on a scan.
        NSUuid uuid;
        try
        {
            uuid = new NSUuid(peripheralUuid);
        }
        catch
        {
            return null;
        }

        var native = this.Manager
            .RetrievePeripheralsWithIdentifiers(uuid)
            .FirstOrDefault();

        return native == null ? null : this.GetPeripheral(native);
    }


    public IEnumerable<IPeripheral> GetConnectedPeripherals()
    {
        // Seed the cache from the OS so peripherals connected via other apps/restored
        // sessions are visible too.
        var connected = this.Manager.RetrieveConnectedPeripherals(Array.Empty<CBUUID>());
        foreach (var native in connected)
            this.GetPeripheral(native);

        return this.peripherals
            .Where(x => x.Value.Status == ConnectionState.Connected)
            .Select(x => x.Value);
    }
    


    static readonly PeripheralScanningOptions peripheralScanningOptions = new PeripheralScanningOptions { AllowDuplicatesKey = true };

    // Guards the scan state below - Scan/StopScan arrive on the caller's thread while the adapter
    // hook runs on the manager's dispatch queue.
    readonly object scanLock = new();

    // Set while a scan subscription is alive, whether or not the native scan is actually running.
    // ScanForPeripherals below PoweredOn is an API-misuse no-op that CoreBluetooth never reports
    // on, and a freshly built CBCentralManager reports Unknown until UpdatedState lands - so the
    // request is parked here and the adapter hook replays it on power-on (issue #1653).
    bool scanRequested;
    CBUUID[]? scanServiceUuids;

    public IObservable<ScanResult> Scan(ScanConfig? scanConfig = null) => Observable.Create<ScanResult>(ob =>
    {
        scanConfig ??= new ScanConfig();

        // Resolved before anything is mutated so a malformed uuid throws straight out of Subscribe
        // without leaving the scan slot claimed.
        var uuids = scanConfig.ServiceUuids is { Length: > 0 }
            ? scanConfig.ServiceUuids.Select(CBUUID.FromString).ToArray()
            : null;

        lock (this.scanLock)
        {
            // Keyed off the request rather than IsScanning: a parked scan is not running yet, but
            // it still owns the single scan slot.
            if (this.scanRequested)
                throw new InvalidOperationException("There is already an existing scan");

            // Both set together - the adapter hook can fire between here and the start below, and
            // it would otherwise issue the parked scan with no service filter.
            this.scanRequested = true;
            this.scanServiceUuids = uuids;
        }
        this.Clear();

        // Subscribed ahead of the native call on purpose - CoreBluetooth can deliver a cached
        // advertisement the instant the scan starts, and subscribing afterwards dropped it.
        var sub = this.ScanResultReceived
            .Subscribe(
                ob.OnNext,
                ob.OnError,
                ob.OnCompleted
            );

        lock (this.scanLock)
            this.StartNativeScan();

        return () =>
        {
            this.StopScan();
            sub.Dispose();
        };
    });


    /// <summary>
    /// Issues the requested scan against CoreBluetooth, but only once the central is actually
    /// powered on. Called again from the adapter hook so a scan asked for against a cold or
    /// powered-off central starts as soon as the adapter comes up (issue #1653).
    /// </summary>
    void StartNativeScan()
    {
        if (!this.scanRequested || this.IsScanning)
            return;

        // Touches Manager on purpose even when it is not up yet - building it is what gets
        // CoreBluetooth to deliver the UpdatedState that brings us back here.
        if (!this.IsAdapterAvailable)
        {
            this.logger.ScanDeferred();
            return;
        }

        this.Manager.ScanForPeripherals(this.scanServiceUuids!, peripheralScanningOptions);
        this.IsScanning = true;
        this.logger.ScanStarted(this.scanServiceUuids?.Length ?? 0);
    }


    public void StopScan()
    {
        lock (this.scanLock)
        {
            this.scanRequested = false;
            this.scanServiceUuids = null;
            this.IsScanning = false;
        }
        this.Manager.StopScan();
    }
    

    public override async void WillRestoreState(CBCentralManager central, NSDictionary dict)
    {
        //this.Manager = central;
        // async void - an exception here would crash the app
        try
        {
            var peripheralArray = (NSArray)dict[CBCentralManager.RestoredStatePeripheralsKey];
            if (peripheralArray == null)
                return;

            for (nuint i = 0; i < peripheralArray.Count; i++)
            {
                var item = peripheralArray.GetItem<CBPeripheral>(i);
                var peripheral = this.GetPeripheral(item);
                await this.services
                    .RunDelegates<IBleDelegate>(
                        x => x.OnPeripheralStateChanged(peripheral),
                        this.logger
                    )
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Error restoring peripheral state");
        }
        // TODO: restore scan? CBCentralManager.RestoredStateScanOptionsKey
    }


    public override void ConnectedPeripheral(CBCentralManager central, CBPeripheral peripheral)
        => this.RunStateChange(peripheral, true, null);


    public override void DisconnectedPeripheral(CBCentralManager central, CBPeripheral peripheral, NSError? error)
        => this.RunStateChange(peripheral, false, error);


    public Subject<ScanResult> ScanResultReceived { get; } = new();
    public override void DiscoveredPeripheral(CBCentralManager central, CBPeripheral peripheral, NSDictionary advertisementData, NSNumber rssi)
    {
        var result = new ScanResult(
            this.GetPeripheral(peripheral),
            rssi?.Int32Value ?? 0,
            new AdvertisementData(advertisementData)
        );
        this.ScanResultReceived.OnNext(result);
    }


    public override void FailedToConnectPeripheral(CBCentralManager central, CBPeripheral peripheral, NSError? error)
        => this.GetPeripheral(peripheral).ConnectionFailed(error);


    readonly Subject<AccessState> stateUpdatedSubj = new();
    public override async void UpdatedState(CBCentralManager central)
    {
        this.logger.ManagerStateChange(central.State);

        var state = central.State.FromNative();
        if (state == AccessState.Unknown)
            return;

        // async void - an exception here would crash the app
        try
        {
            this.stateUpdatedSubj.OnNext(state);

            // Keyed off the native state rather than the mapped AccessState: Resetting maps to
            // Available, but CoreBluetooth invalidates every connection for it just as it does for
            // PoweredOff. Ahead of the delegates on purpose - a consumer handling OnAdapterStateChanged
            // should see peripheral state that already agrees with the adapter (issue #1652).
            this.OnAdapterStateChanged(central.State == CBManagerState.PoweredOn);

            await this.services.RunDelegates<IBleDelegate>(
                x => x.OnAdapterStateChanged(state),
                this.logger
            );
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Error processing adapter state change to {State}", state);
        }
    }


    void OnAdapterStateChanged(bool available)
    {
        lock (this.scanLock)
        {
            if (available)
            {
                this.StartNativeScan();
            }
            else
            {
                // CoreBluetooth tears the scan down when the adapter drops. The request stays
                // parked so it resumes on power-on instead of dying silently (issue #1653).
                this.IsScanning = false;
            }
        }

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


    void Clear()
    {
        // wrappers nobody holds any more are gone for good
        this.evicted
            .Where(x => !x.Value.TryGetTarget(out _))
            .ToList()
            .ForEach(x => this.evicted.TryRemove(x.Key, out _));

        this.peripherals
            .Where(x => x.Value.Status != ConnectionState.Connected && !x.Value.IsAwaitingReconnect)
            .ToList()
            .ForEach(x =>
            {
                if (this.peripherals.TryRemove(x.Key, out var removed))
                    this.evicted[x.Key] = new WeakReference<Peripheral>(removed);
            });
    }


    void RunStateChange(CBPeripheral peripheral, bool connected, NSError? error)
    {
        this.logger.PeripheralStateChange(peripheral.Identifier, connected, error?.LocalizedDescription ?? "None");

        var p = this.GetPeripheral(peripheral);
        var status = connected ? ConnectionState.Connected : ConnectionState.Disconnected;
        p.ReceiveStateChange(status);

        this.services.RunDelegates<IBleDelegate>(x => x.OnPeripheralStateChanged(p), this.logger);
    }


    readonly ConcurrentDictionary<string, Peripheral> peripherals = new();

    // Peripherals a new scan evicted from the dictionary. The app may still hold one, and minting a second wrapper
    // took the CBPeripheral's delegate away from it - ConnectAsync on the IPeripheral the app held then timed out,
    // because every callback went to the new wrapper. Weak, so a wrapper nobody holds is still collected.
    readonly ConcurrentDictionary<string, WeakReference<Peripheral>> evicted = new();

    Peripheral GetPeripheral(CBPeripheral peripheral) => this.peripherals.GetOrAdd(
        peripheral.Identifier.ToString(),
        x => this.Revive(x, peripheral) ?? new Peripheral(this, peripheral, this.operations, this.peripheralLogger)
    );


    // A wrapper the app held through an eviction and connects again, without a scan result or lookup reviving it,
    // goes back in the dictionary - left out, GetConnectedPeripherals omitted it and the adapter hooks skipped it
    internal void Track(Peripheral peripheral)
    {
        var identifier = peripheral.Native.Identifier.ToString();
        this.evicted.TryRemove(identifier, out _);
        this.peripherals.TryAdd(identifier, peripheral);
    }


    Peripheral? Revive(string identifier, CBPeripheral native)
    {
        if (!this.evicted.TryRemove(identifier, out var weak) || !weak.TryGetTarget(out var held))
            return null;

        // CoreBluetooth hands back the same CBPeripheral while anything holds it, and the held wrapper does - a
        // different instance would mean the wrapper is bound to a peripheral the central no longer knows
        if (!ReferenceEquals(held.Native, native) && held.Native.Handle != native.Handle)
            return null;

        native.Delegate = held;
        return held;
    }
}