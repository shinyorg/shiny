using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Shiny.BluetoothLE.Bluez;
using Shiny.BluetoothLE.Intrastructure;
using Tmds.DBus.Protocol;
using MessageNotification = Tmds.DBus.Protocol.Notification<Tmds.DBus.Protocol.Message>;
using Shiny.BluetoothLE.Infrastructure;

namespace Shiny.BluetoothLE;


public class BleManager : INativeBleManager, IAsyncDisposable
{
    readonly IOperationQueue operations;
    readonly ILogger<BleManager> logger;
    readonly ILogger<Peripheral> peripheralLogger;
    DBusConnection? connection;
    bool ownsConnection = true;
    string adapterPath = BluezConstants.DefaultAdapterPath;
    Task? connecting;
    BluezAdapter? adapter;
    readonly ConcurrentDictionary<string, Peripheral> peripherals = new();


    public BleManager(
        IOperationQueue operations,
        ILogger<BleManager> logger,
        ILogger<Peripheral> peripheralLogger)
    {
        this.operations = operations;
        this.logger = logger;
        this.peripheralLogger = peripheralLogger;
    }


    public bool IsScanning { get; private set; }
    public AccessState CurrentAccess => AccessState.Unknown;

    /// <summary>
    /// The system bus connection, or null until Bluetooth is first used.
    /// </summary>
    public DBusConnection? Connection => this.connection;

    /// <summary>
    /// The BlueZ adapter object path (e.g. <c>/org/bluez/hci0</c>), or null until Bluetooth is first used.
    /// </summary>
    public string? AdapterObjectPath => this.adapter?.ObjectPath;

    object? INativeBleManager.NativeObject => this.AdapterObjectPath;
    public event EventHandler<object>? NativeObjectLoaded;

    /// <summary>
    /// Uses a system bus connection and/or BlueZ adapter supplied by the caller instead of the system bus and
    /// <c>/org/bluez/hci0</c>. Only before Bluetooth is first used - it throws once the connection exists. A supplied
    /// connection must already be connected, and is not disposed with this manager.
    /// <b>Advanced - only with deep knowledge of BlueZ and D-Bus.</b> Shiny assumes it owns the connection, and one
    /// shared with other code can silently break discovery and notifications (a handler that throws on it
    /// disconnects everything).
    /// </summary>
    /// <param name="connection">A connected system bus connection, or null to let Shiny open its own.</param>
    /// <param name="adapterObjectPath">The BlueZ adapter object path (e.g. <c>/org/bluez/hci1</c>), or null for <c>/org/bluez/hci0</c>.</param>
    public void SetConnection(DBusConnection? connection, string? adapterObjectPath = null)
    {
        if (this.connection != null)
            throw new InvalidOperationException("The D-Bus connection already exists - it can only be set before Bluetooth is first used");

        if (adapterObjectPath != null)
        {
            if (!adapterObjectPath.StartsWith("/org/bluez/"))
                throw new ArgumentException("Expected a BlueZ adapter object path such as /org/bluez/hci1", nameof(adapterObjectPath));

            this.adapterPath = adapterObjectPath.TrimEnd('/');
        }
        if (connection != null)
        {
            this.connection = connection;
            this.connecting = Task.CompletedTask;
            this.ownsConnection = false;
        }
        this.logger.LogWarning("The BlueZ connection/adapter was set externally ({AdapterPath})", this.adapterPath);
    }


    Task INativeBleManager.SetNativeObjectAsync(object native, CancellationToken cancelToken)
    {
        switch (native)
        {
            case string path:
                this.SetConnection(null, path);
                break;

            case DBusConnection conn:
                this.SetConnection(conn);
                break;

            default:
                throw new ArgumentException($"Expected a BlueZ adapter object path or a DBusConnection, got {native?.GetType().FullName ?? "null"}", nameof(native));
        }
        return Task.CompletedTask;
    }


    void RaiseNativeObjectLoaded(object native)
    {
        // a diagnostics subscriber must never break the call that loaded the native object
        try
        {
            this.NativeObjectLoaded?.Invoke(this, native);
        }
        catch (Exception ex)
        {
            this.logger.LogWarning(ex, "A NativeObjectLoaded handler threw");
        }
    }


    async Task<DBusConnection> GetConnectionAsync(CancellationToken ct = default)
    {
        if (this.connection == null)
        {
            this.connection = new DBusConnection(DBusAddress.System!);
            this.connecting = this.connection.ConnectAsync().AsTask();
        }
        // every caller waits on the one connect, so a caller that cancels stops waiting without
        // abandoning the connection for the others - and none of them gets it before it is up
        await this.connecting!.WaitAsync(ct).ConfigureAwait(false);
        return this.connection;
    }


    async Task<BluezAdapter> GetAdapterAsync(CancellationToken ct = default)
    {
        if (this.adapter == null)
        {
            var conn = await this.GetConnectionAsync(ct).ConfigureAwait(false);
            // two callers can both get here - only the one that wins reports the load
            var created = new BluezAdapter(conn, this.adapterPath);
            if (Interlocked.CompareExchange(ref this.adapter, created, null) == null)
                this.RaiseNativeObjectLoaded(created.ObjectPath);
        }
        return this.adapter;
    }


    public IObservable<AccessState> RequestAccess() => ObservableTask.FromAsync(async ct =>
    {
        try
        {
            var adapter = await this.GetAdapterAsync(ct).ConfigureAwait(false);
            var powered = await adapter.GetPoweredAsync(ct).ConfigureAwait(false);
            return powered ? AccessState.Available : AccessState.Disabled;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return AccessState.NotSupported;
        }
    });


    public IPeripheral? GetKnownPeripheral(string peripheralUuid)
        => this.peripherals.Values.FirstOrDefault(x => x.Uuid.Equals(peripheralUuid, StringComparison.InvariantCultureIgnoreCase));


    public IEnumerable<IPeripheral> GetConnectedPeripherals()
        => this.peripherals.Values.Where(x => x.Status == ConnectionState.Connected);


    // The running scan's teardown - StopScan used to only clear IsScanning, leaving BlueZ discovering and the
    // D-Bus matches delivering into a scan the app had stopped.
    ScanSession? activeScan;


    public void StopScan()
    {
        // torn down (its StopDiscovery queued) before the slot frees up, so a scan started next queues its
        // StartDiscovery behind it
        var scan = Volatile.Read(ref this.activeScan);
        scan?.Dispose();
        if (scan != null)
            Interlocked.CompareExchange(ref this.activeScan, null, scan);

        this.IsScanning = Volatile.Read(ref this.activeScan) != null;
    }


    // StopDiscovery and SetDiscoveryFilter/StartDiscovery run in the order they were asked for. The stop used to be
    // fire-and-forget, so a scan restarted straight away could have BlueZ process its filter before the old stop
    // (which drops the client's filter - the new scan ran without "le") or the stop after its StartDiscovery (which
    // ended discovery under a live scan).
    readonly object discoveryLock = new();
    Task discoveryChain = Task.CompletedTask;

    Task EnqueueDiscovery(Func<Task> operation)
    {
        lock (this.discoveryLock)
        {
            var next = this.discoveryChain
                .ContinueWith(_ => operation(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default)
                .Unwrap();
            this.discoveryChain = next;
            return next;
        }
    }


    public IObservable<ScanResult> Scan(ScanConfig? scanConfig = null) => Observable.Create<ScanResult>(ob =>
    {
        var session = new ScanSession(this, ob, scanConfig?.ServiceUuids);
        if (Interlocked.CompareExchange(ref this.activeScan, session, null) != null)
            throw new InvalidOperationException("There is already an existing scan");

        this.IsScanning = true;
        _ = Task.Run(() => session.StartAsync());

        return () =>
        {
            session.Dispose();
            Interlocked.CompareExchange(ref this.activeScan, null, session);
            this.IsScanning = Volatile.Read(ref this.activeScan) != null;
        };
    });


    /// <summary>
    /// One scan: its D-Bus matches, its cancellation and its teardown, so StopScan and the subscription's dispose
    /// end it the same way - once.
    /// </summary>
    sealed class ScanSession(BleManager manager, IObserver<ScanResult> observer, string[]? serviceUuids) : IDisposable
    {
        readonly CancellationTokenSource cts = new();
        readonly List<IDisposable> matches = new();
        readonly object sync = new();
        bool disposed;

        public BleManager Manager => manager;
        public IObserver<ScanResult> Observer => observer;
        public string[]? ServiceUuids => serviceUuids;


        public async Task StartAsync()
        {
            var ct = this.cts.Token;
            try
            {
                var conn = await manager.GetConnectionAsync(ct).ConfigureAwait(false);
                var adapter = await manager.GetAdapterAsync(ct).ConfigureAwait(false);

                // Watch for InterfacesAdded signals on ObjectManager for new devices
                var ifaceRule = new MatchRule
                {
                    Type = MessageType.Signal,
                    Interface = BluezConstants.ObjectManagerInterface,
                    Member = "InterfacesAdded"
                };

                this.Track(await conn.AddMatchAsync(
                    ifaceRule,
                    static (Message msg, object? _) => msg,
                    static (MessageNotification n) =>
                    {
                        // IsCompletion first: on a value notification, reading Exception throws, and a
                        // handler that throws makes Tmds disconnect the whole connection - which ends
                        // BlueZ discovery, notifications and every other call on it.
                        if (n.IsCompletion) return;
                        var ctx = (ScanSession)n.State!;
                        try
                        {
                            ctx.Manager.ProcessInterfacesAdded(n.Value, ctx);
                        }
                        catch (Exception exc)
                        {
                            ctx.Manager.logger.BluezError(exc, "Error processing InterfacesAdded");
                        }
                    },
                    emitOnCapturedContext: false,
                    ObserverFlags.None,
                    this
                ).ConfigureAwait(false));

                // Also watch PropertiesChanged on device paths for RSSI and advertisement updates
                var propsRule = new MatchRule
                {
                    Type = MessageType.Signal,
                    Interface = BluezConstants.PropertiesInterface,
                    Member = "PropertiesChanged"
                };

                this.Track(await conn.AddMatchAsync(
                    propsRule,
                    static (Message msg, object? _) => msg,
                    static (MessageNotification n) =>
                    {
                        // IsCompletion first: on a value notification, reading Exception throws, and a
                        // handler that throws makes Tmds disconnect the whole connection - which ends
                        // BlueZ discovery, notifications and every other call on it.
                        if (n.IsCompletion) return;
                        var ctx = (ScanSession)n.State!;
                        try
                        {
                            ctx.Manager.ProcessPropertiesChanged(n.Value, ctx);
                        }
                        catch (Exception exc)
                        {
                            ctx.Manager.logger.BluezError(exc, "Error processing PropertiesChanged");
                        }
                    },
                    emitOnCapturedContext: false,
                    ObserverFlags.None,
                    this
                ).ConfigureAwait(false));

                // Emit scan results for already-known devices
                await manager.EmitExistingDevicesAsync(conn, this, ct).ConfigureAwait(false);

                // Set the LE discovery filter and start discovery - behind any StopDiscovery still queued by the
                // previous scan
                await manager.EnqueueDiscovery(async () =>
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        await adapter.SetDiscoveryFilterAsync("le", ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // filter may not be supported - proceed anyway
                    }
                    await adapter.StartDiscoveryAsync(ct).ConfigureAwait(false);
                }).ConfigureAwait(false);
                manager.logger.ScanStarted();
            }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested)
                    observer.OnError(ex);
            }
        }


        // A match that lands after the scan was torn down (dispose ran while AddMatchAsync was in flight) is
        // released straight away - added to the list afterwards, it leaked and kept delivering.
        void Track(IDisposable match)
        {
            bool dispose;
            lock (this.sync)
            {
                dispose = this.disposed;
                if (!dispose)
                    this.matches.Add(match);
            }
            if (dispose)
                match.Dispose();
        }


        public bool IsActive
        {
            get
            {
                lock (this.sync)
                    return !this.disposed;
            }
        }


        public void Dispose()
        {
            IDisposable[] toDispose;
            lock (this.sync)
            {
                if (this.disposed)
                    return;

                this.disposed = true;
                toDispose = this.matches.ToArray();
                this.matches.Clear();
            }

            this.cts.Cancel();
            foreach (var match in toDispose)
                match.Dispose();

            this.cts.Dispose();
            manager.logger.ScanStopped();

            _ = manager.EnqueueDiscovery(async () =>
            {
                try
                {
                    var adapter = await manager.GetAdapterAsync().ConfigureAwait(false);
                    await adapter.StopDiscoveryAsync().ConfigureAwait(false);
                }
                catch
                {
                    // best effort
                }
            });
        }
    }


    void ProcessInterfacesAdded(Message message, ScanSession scan)
    {
        var reader = message.GetBodyReader();
        var objectPath = (string)reader.ReadObjectPath();

        // Check if this is a device under our adapter
        if (!objectPath.StartsWith(this.adapterPath + "/"))
            return;

        var interfacesEnd = reader.ReadArrayStart(DBusType.DictEntry);
        while (reader.HasNext(interfacesEnd))
        {
            var iface = reader.ReadString();
            if (iface == BluezConstants.DeviceInterface)
            {
                var props = BluezDeviceProperties.Read(ref reader);
                if (props.Address != null)
                {
                    var peripheral = this.GetOrCreatePeripheral(objectPath, props.Address, props.Name);
                    peripheral.Advertisement = props;
                    this.Report(scan, peripheral, props);
                }
            }
            else
            {
                var propsEnd = reader.ReadArrayStart(DBusType.DictEntry);
                while (reader.HasNext(propsEnd))
                {
                    reader.ReadString();
                    reader.SkipVariant();
                }
            }
        }
    }


    void ProcessPropertiesChanged(Message message, ScanSession scan)
    {
        var path = message.PathAsString;
        if (path == null || !path.StartsWith(this.adapterPath + "/dev_"))
            return;

        var reader = message.GetBodyReader();
        var iface = reader.ReadString();
        if (iface != BluezConstants.DeviceInterface)
            return;

        // Check if we already know this peripheral
        if (!this.peripherals.TryGetValue(path, out var peripheral))
            return;

        var changed = BluezDeviceProperties.Read(ref reader);
        if (changed.Name != null)
            peripheral.Name = changed.Name;

        if (changed.Connected != null)
            peripheral.ReceiveConnectionChange(changed.Connected.Value);

        // PropertiesChanged only carries what changed - an RSSI update has no manufacturer data, so it is merged
        // over what is known about the device, or every update after the first would report an empty advertisement
        var merged = peripheral.Advertisement;
        merged.Merge(changed);

        var hasUpdate =
            changed.Rssi != null ||
            changed.Name != null ||
            changed.ManufacturerData != null ||
            changed.ServiceData != null ||
            changed.Uuids != null ||
            changed.TxPower != null;

        if (hasUpdate)
            this.Report(scan, peripheral, merged);
    }


    void Report(ScanSession scan, Peripheral peripheral, BluezDeviceProperties props)
    {
        // the filter applies to every report - it used to be applied only to devices BlueZ already knew, so a
        // filtered scan passed every newly discovered device through
        if (!scan.IsActive || !props.MatchesServiceFilter(scan.ServiceUuids))
            return;

        scan.Observer.OnNext(new ScanResult(peripheral, props.Rssi ?? 0, props.ToAdvertisementData()));
    }


    async Task EmitExistingDevicesAsync(DBusConnection conn, ScanSession scan, CancellationToken ct)
    {
        var msg = conn.CreateMethodCall(
            BluezConstants.Service,
            "/",
            BluezConstants.ObjectManagerInterface,
            "GetManagedObjects"
        );

        // GetManagedObjects returns a{oa{sa{sv}}} which we parse via MessageValueReader
        var devices = await conn.CallAsync(
            msg,
            static (Message reply, object? state) =>
            {
                var result = new List<(string Path, BluezDeviceProperties Props)>();
                var devicePrefix = (string)state!;
                var reader = reply.GetBodyReader();

                var objectsEnd = reader.ReadArrayStart(DBusType.DictEntry);
                while (reader.HasNext(objectsEnd))
                {
                    var path = (string)reader.ReadObjectPath();
                    var interfacesEnd = reader.ReadArrayStart(DBusType.DictEntry);

                    while (reader.HasNext(interfacesEnd))
                    {
                        var iface = reader.ReadString();
                        if (iface == BluezConstants.DeviceInterface && path.StartsWith(devicePrefix))
                        {
                            var props = BluezDeviceProperties.Read(ref reader);
                            if (props.Address != null)
                                result.Add((path, props));
                        }
                        else
                        {
                            var propsEnd = reader.ReadArrayStart(DBusType.DictEntry);
                            while (reader.HasNext(propsEnd))
                            {
                                reader.ReadString();
                                reader.SkipVariant();
                            }
                        }
                    }
                }

                return result;
            },
            ct,
            this.adapterPath + "/"
        ).ConfigureAwait(false);

        foreach (var dev in devices)
        {
            var peripheral = this.GetOrCreatePeripheral(dev.Path, dev.Props.Address!, dev.Props.Name);
            peripheral.Advertisement = dev.Props;
            this.Report(scan, peripheral, dev.Props);
        }
    }


    Peripheral GetOrCreatePeripheral(string objectPath, string uuid, string? name)
    {
        return this.peripherals.GetOrAdd(objectPath, _ =>
        {
            this.logger.DeviceDiscovered(objectPath);
            return new Peripheral(
                this.connection!,
                objectPath,
                uuid,
                name,
                this.operations,
                this.peripheralLogger
            );
        });
    }


    public async ValueTask DisposeAsync()
    {
        if (this.connection != null)
        {
            if (this.ownsConnection)
                this.connection.Dispose();
            this.connection = null;
            this.connecting = null;
        }
    }
}
