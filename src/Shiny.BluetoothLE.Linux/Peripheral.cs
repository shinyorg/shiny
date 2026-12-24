using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Shiny.BluetoothLE.Bluez;
using Shiny.BluetoothLE.Intrastructure;
using Tmds.DBus.Protocol;
using MessageNotification = Tmds.DBus.Protocol.Notification<Tmds.DBus.Protocol.Message>;
using Shiny.BluetoothLE.Infrastructure;

namespace Shiny.BluetoothLE;


public partial class Peripheral : INativePeripheral
{
    readonly DBusConnection connection;
    readonly BluezDevice device;
    readonly IOperationQueue operations;
    readonly ILogger logger;
    readonly Subject<ConnectionState> connSubj = new();
    readonly Subject<BleException> connFailedSubj = new();
    IDisposable? autoReconnectSub;


    internal Peripheral(
        DBusConnection connection,
        string objectPath,
        string uuid,
        string? name,
        IOperationQueue operations,
        ILogger logger)
    {
        this.connection = connection;
        this.device = new BluezDevice(connection, objectPath);
        this.Uuid = uuid;
        this.Name = name;
        this.operations = operations;
        this.logger = logger;
    }


    /// <summary>
    /// The BlueZ device object path (e.g. <c>/org/bluez/hci0/dev_AA_BB_CC_DD_EE_FF</c>).
    /// </summary>
    public string ObjectPath => this.device.ObjectPath;

    /// <summary>
    /// The system bus connection this peripheral talks to BlueZ over.
    /// </summary>
    public DBusConnection Connection => this.connection;

    object? INativePeripheral.NativeObject => this.ObjectPath;
    public string Uuid { get; }
    public string? Name { get; internal set; }
    public int Mtu => 512 - BleConstants.AttHeaderSize; // BlueZ negotiates MTU internally; 512 is a safe assumed ATT MTU
    public ConnectionState Status { get; private set; } = ConnectionState.Disconnected;

    /// <summary>What the scan last heard from this device - PropertiesChanged updates are merged over it.</summary>
    internal BluezDeviceProperties Advertisement { get; set; } = new();


    public void Connect(ConnectionConfig? config = null)
    {
        // A Connect that downgrades to AutoConnect: false takes the previous subscription with it, and a repeated
        // Connect no longer stacks a second one
        this.autoReconnectSub?.Dispose();
        this.autoReconnectSub = null;

        // BlueZ reports Connected through the device's own PropertiesChanged. That used to be read only by the
        // scan's match, so once the scan stopped a dropped link was never reported and AutoConnect never fired.
        this.EnsureConnectionWatch();

        var arc = config?.AutoConnect ?? true;
        if (arc)
        {
            // Skip the value WhenStatusChanged replays on subscribe BEFORE filtering - filtering first dropped a
            // replayed Connected and swallowed the first real disconnect instead
            this.autoReconnectSub = this
                .WhenStatusChanged()
                .Skip(1)
                .Where(x => x == ConnectionState.Disconnected)
                .Subscribe(_ => this.Reconnect());
        }

        // Connecting is reported here rather than on the background task, so a CancelConnection still finishing
        // can't land its Disconnected after it
        var epoch = Interlocked.Increment(ref this.connectionEpoch);
        this.SetStatus(ConnectionState.Connecting);

        _ = Task.Run(async () =>
        {
            try
            {
                await this.device.ConnectAsync().ConfigureAwait(false);
                if (Volatile.Read(ref this.connectionEpoch) == epoch)
                    this.SetStatus(ConnectionState.Connected);
            }
            catch (Exception ex)
            {
                if (Volatile.Read(ref this.connectionEpoch) == epoch)
                {
                    this.SetStatus(ConnectionState.Disconnected);
                    this.connFailedSubj.OnNext(new BleException(ex.Message));
                }
            }
        });
    }


    // bumped by every Connect and CancelConnection - a background task whose epoch has moved on belongs to a
    // connection attempt the app has since replaced, and reports nothing
    int connectionEpoch;


    int reconnecting;

    // Re-issues Device1.Connect while auto-reconnect is armed. BlueZ answers a device that is out of range with
    // an error and no further signal, so a failed attempt is retried here rather than waiting for a disconnect
    // that will never come.
    void Reconnect()
    {
        if (Interlocked.CompareExchange(ref this.reconnecting, 1, 0) != 0)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                while (this.autoReconnectSub != null && this.Status != ConnectionState.Connected)
                {
                    try
                    {
                        await this.device.ConnectAsync().ConfigureAwait(false);
                        this.SetStatus(ConnectionState.Connected);
                    }
                    catch (Exception ex)
                    {
                        this.logger.BluezError(ex, "Auto-reconnect attempt failed");
                        await Task.Delay(ReconnectRetryDelay).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                Interlocked.Exchange(ref this.reconnecting, 0);
            }
        });
    }

    static readonly TimeSpan ReconnectRetryDelay = TimeSpan.FromSeconds(2);


    public void CancelConnection()
    {
        this.autoReconnectSub?.Dispose();
        this.autoReconnectSub = null;

        // The watch is stopped and Disconnecting reported here, not on the background task: CancelConnection followed
        // straight away by Connect (the usual reconnect) used to have the old task remove the new connection's watch
        // and report Disconnected over the new attempt, which started auto-reconnect against a live link
        var epoch = Interlocked.Increment(ref this.connectionEpoch);
        this.StopConnectionWatch();
        this.SetStatus(ConnectionState.Disconnecting);

        _ = Task.Run(async () =>
        {
            try
            {
                await this.device.DisconnectAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                this.logger.BluezError(ex, "Error disconnecting from device");
            }
            finally
            {
                if (Volatile.Read(ref this.connectionEpoch) == epoch)
                    this.SetStatus(ConnectionState.Disconnected);
            }
        });
    }


    readonly object statusLock = new();

    // The connect call, the device's own PropertiesChanged and the scan's can all report the same transition -
    // only a real change is emitted
    void SetStatus(ConnectionState state)
    {
        lock (this.statusLock)
        {
            if (this.Status == state)
                return;

            this.Status = state;
        }
        this.connSubj.OnNext(state);
    }


    readonly object watchLock = new();
    IDisposable? connectionWatch;
    bool watchRequested;

    void EnsureConnectionWatch()
    {
        lock (this.watchLock)
        {
            if (this.watchRequested)
                return;

            this.watchRequested = true;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var rule = new MatchRule
                {
                    Type = MessageType.Signal,
                    Interface = BluezConstants.PropertiesInterface,
                    Member = "PropertiesChanged",
                    Path = this.device.ObjectPath
                };

                var match = await this.connection.AddMatchAsync(
                    rule,
                    static (Message msg, object? _) => msg,
                    static (MessageNotification n) =>
                    {
                        // IsCompletion first: on a value notification, reading Exception throws, and a
                        // handler that throws makes Tmds disconnect the whole connection.
                        if (n.IsCompletion) return;
                        var peripheral = (Peripheral)n.State!;
                        try
                        {
                            var reader = n.Value.GetBodyReader();
                            var iface = reader.ReadString();
                            if (iface != BluezConstants.DeviceInterface)
                                return;

                            var changed = BluezDeviceProperties.Read(ref reader);
                            if (changed.Connected != null)
                                peripheral.ReceiveConnectionChange(changed.Connected.Value);
                        }
                        catch (Exception ex)
                        {
                            peripheral.logger.BluezError(ex, "Error processing device PropertiesChanged");
                        }
                    },
                    emitOnCapturedContext: false,
                    ObserverFlags.None,
                    this
                ).ConfigureAwait(false);

                // CancelConnection may have run (or another watch landed) while the match was being added
                bool dispose;
                lock (this.watchLock)
                {
                    dispose = !this.watchRequested || this.connectionWatch != null;
                    if (!dispose)
                        this.connectionWatch = match;
                }
                if (dispose)
                    match.Dispose();
            }
            catch (Exception ex)
            {
                lock (this.watchLock)
                    this.watchRequested = false;

                this.logger.BluezError(ex, "Could not watch the device connection state");
            }
        });
    }


    void StopConnectionWatch()
    {
        IDisposable? watch;
        lock (this.watchLock)
        {
            this.watchRequested = false;
            watch = this.connectionWatch;
            this.connectionWatch = null;
        }
        watch?.Dispose();
    }


    public IObservable<ConnectionState> WhenStatusChanged() => Observable.Create<ConnectionState>(ob =>
    {
        ob.OnNext(this.Status);
        return this.connSubj.Subscribe(ob.OnNext);
    });


    public IObservable<BleException> WhenConnectionFailed() => this.connFailedSubj;
    public IObservable<Unit> WhenServicesChanged() => Observable.Never<Unit>();


    public IObservable<int> ReadRssi() => ObservableTask.FromAsync(async ct =>
    {
        var rssi = await this.device.GetRssiAsync(ct).ConfigureAwait(false);
        return (int)rssi;
    });


    public IObservable<BleServiceInfo> GetService(string serviceUuid) => this
        .GetServices()
        .Select(services =>
        {
            var svc = services.FirstOrDefault(x => BluezUuid.AreEqual(x.Uuid, serviceUuid));
            return svc ?? throw new InvalidOperationException($"Service '{serviceUuid}' not found");
        });


    public IObservable<IReadOnlyList<BleServiceInfo>> GetServices() => this.operations.QueueToObservable(async ct =>
    {
        if (this.Status != ConnectionState.Connected)
            throw new InvalidOperationException("GATT is not connected");

        // Wait for services resolved
        for (var i = 0; i < 50; i++)
        {
            if (await this.device.GetServicesResolvedAsync(ct).ConfigureAwait(false))
                break;
            await Task.Delay(100, ct).ConfigureAwait(false);
        }

        var services = await this.DiscoverGattServicesAsync(ct).ConfigureAwait(false);
        return (IReadOnlyList<BleServiceInfo>)services.Select(s => new BleServiceInfo(s.uuid)).ToList();
    });


    public IObservable<BleCharacteristicInfo> GetCharacteristic(string serviceUuid, string characteristicUuid) => this
        .GetCharacteristics(serviceUuid)
        .Select(chars =>
        {
            var ch = chars.FirstOrDefault(x => BluezUuid.AreEqual(x.Uuid, characteristicUuid));
            return ch ?? throw new InvalidOperationException($"Characteristic '{characteristicUuid}' not found in service '{serviceUuid}'");
        });


    public IObservable<IReadOnlyList<BleCharacteristicInfo>> GetCharacteristics(string serviceUuid) => this.operations.QueueToObservable(async ct =>
    {
        if (this.Status != ConnectionState.Connected)
            throw new InvalidOperationException("GATT is not connected");

        var services = await this.DiscoverGattServicesAsync(ct).ConfigureAwait(false);
        var service = services.FirstOrDefault(s => BluezUuid.AreEqual(s.uuid, serviceUuid));
        if (service.path == null)
            throw new InvalidOperationException($"Service '{serviceUuid}' not found");

        var chars = await this.DiscoverGattCharacteristicsAsync(service.path, ct).ConfigureAwait(false);
        var serviceInfo = new BleServiceInfo(serviceUuid);

        return (IReadOnlyList<BleCharacteristicInfo>)chars
            .Select(c => new BleCharacteristicInfo(serviceInfo, c.uuid, c.notifying, c.properties))
            .ToList();
    });


    public IObservable<BleCharacteristicResult> ReadCharacteristic(string serviceUuid, string characteristicUuid) => this.operations.QueueToObservable(async ct =>
    {
        var charPath = await this.FindCharacteristicPathAsync(serviceUuid, characteristicUuid, ct).ConfigureAwait(false);
        var ch = new BluezGattCharacteristic(this.connection, charPath);
        var data = await ch.ReadValueAsync(ct).ConfigureAwait(false);
        var flags = await ch.GetFlagsAsync(ct).ConfigureAwait(false);

        return new BleCharacteristicResult(
            new BleCharacteristicInfo(
                new BleServiceInfo(serviceUuid),
                characteristicUuid,
                false,
                BluezGattCharacteristic.FlagsToProperties(flags)
            ),
            BleCharacteristicEvent.Read,
            data
        );
    });


    public IObservable<BleCharacteristicResult> WriteCharacteristic(string serviceUuid, string characteristicUuid, byte[] data, bool withResponse = true)
        => this.operations.QueueToObservable(async ct =>
    {
        var charPath = await this.FindCharacteristicPathAsync(serviceUuid, characteristicUuid, ct).ConfigureAwait(false);
        var ch = new BluezGattCharacteristic(this.connection, charPath);
        await ch.WriteValueAsync(data, withResponse, ct).ConfigureAwait(false);
        var flags = await ch.GetFlagsAsync(ct).ConfigureAwait(false);

        return new BleCharacteristicResult(
            new BleCharacteristicInfo(
                new BleServiceInfo(serviceUuid),
                characteristicUuid,
                false,
                BluezGattCharacteristic.FlagsToProperties(flags)
            ),
            withResponse ? BleCharacteristicEvent.Write : BleCharacteristicEvent.WriteWithoutResponse,
            data
        );
    });


    record NotifyContext(string ServiceUuid, string CharacteristicUuid, IObserver<BleCharacteristicResult> Observer);

    // One BlueZ notify session per characteristic, shared by every subscriber: BlueZ answers a second StartNotify from
    // the same client with org.bluez.Error.InProgress, and one subscriber's StopNotify silenced the others
    readonly Dictionary<string, IObservable<BleCharacteristicResult>> notifiers = new();

    public IObservable<BleCharacteristicResult> NotifyCharacteristic(string serviceUuid, string characteristicUuid, bool useIndicationsIfAvailable = true)
    {
        var key = BluezUuid.Normalize(serviceUuid) + "/" + BluezUuid.Normalize(characteristicUuid);
        lock (this.notifiers)
        {
            if (this.notifiers.TryGetValue(key, out var existing))
                return existing;

            IObservable<BleCharacteristicResult>? shared = null;
            shared = this
                .WhenStatusChanged()
                .DistinctUntilChanged()
                // BlueZ ends notifications with the link - each connection gets a session of its own, so a
                // subscriber kept across a reconnect carries on, and one joining after it isn't left on a dead one
                .Select(x => x == ConnectionState.Connected
                    ? this.NotifySession(serviceUuid, characteristicUuid)
                    : Observable.Empty<BleCharacteristicResult>()
                )
                .Switch()
                .Finally(() =>
                {
                    lock (this.notifiers)
                    {
                        var isCurrent = this.notifiers.TryGetValue(key, out var current) && ReferenceEquals(current, shared);
                        if (isCurrent)
                            this.notifiers.Remove(key);
                    }
                })
                .Publish()
                .RefCount();

            this.notifiers.Add(key, shared);
            return shared;
        }
    }


    IObservable<BleCharacteristicResult> NotifySession(string serviceUuid, string characteristicUuid)
        => Observable.Create<BleCharacteristicResult>(ob =>
    {
        var cts = new CancellationTokenSource();
        var token = cts.Token;
        var gate = new object();
        var disposed = false;
        IDisposable? signalSub = null;

        _ = Task.Run(async () =>
        {
            try
            {
                var charPath = await this.FindCharacteristicPathAsync(serviceUuid, characteristicUuid, token).ConfigureAwait(false);
                var ch = new BluezGattCharacteristic(this.connection, charPath);
                var flags = await ch.GetFlagsAsync(token).ConfigureAwait(false);
                var charInfo = new BleCharacteristicInfo(
                    new BleServiceInfo(serviceUuid),
                    characteristicUuid,
                    true,
                    BluezGattCharacteristic.FlagsToProperties(flags)
                );

                // Watch for PropertiesChanged on the characteristic for Value changes
                var rule = new MatchRule
                {
                    Type = MessageType.Signal,
                    Interface = BluezConstants.PropertiesInterface,
                    Member = "PropertiesChanged",
                    Path = charPath
                };

                var match = await this.connection.AddMatchAsync(
                    rule,
                    static (Message msg, object? _) => msg,
                    static (MessageNotification n) =>
                    {
                        // IsCompletion first: on a value notification, reading Exception throws, and a
                        // handler that throws makes Tmds disconnect the whole connection.
                        if (n.IsCompletion) return;
                        var ctx = (NotifyContext)n.State!;

                        try
                        {
                            var reader = n.Value.GetBodyReader();
                            var iface = reader.ReadString();
                            if (iface != BluezConstants.GattCharacteristicInterface)
                                return;

                            // Read the changed properties dict a{sv}
                            var arrayEnd = reader.ReadArrayStart(DBusType.DictEntry);
                            while (reader.HasNext(arrayEnd))
                            {
                                var propName = reader.ReadString();
                                if (propName == "Value")
                                {
                                    var data = reader.ReadByteArrayVariant();
                                    var info = new BleCharacteristicInfo(
                                        new BleServiceInfo(ctx.ServiceUuid),
                                        ctx.CharacteristicUuid,
                                        true,
                                        (CharacteristicProperties)0
                                    );
                                    ctx.Observer.OnNext(new BleCharacteristicResult(info, BleCharacteristicEvent.Notification, data));
                                }
                                else
                                {
                                    reader.SkipVariant();
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            // Reported to this subscriber rather than thrown, which would take the
                            // connection - and every other subscriber on it - down with it.
                            ctx.Observer.OnError(ex);
                        }
                    },
                    emitOnCapturedContext: false,
                    ObserverFlags.None,
                    new NotifyContext(serviceUuid, characteristicUuid, ob)
                ).ConfigureAwait(false);

                // the subscription may have been disposed while the match was being added - assigned afterwards,
                // the match leaked and kept delivering to a dead observer
                bool release;
                lock (gate)
                {
                    release = disposed;
                    if (!release)
                        signalSub = match;
                }
                if (release)
                {
                    match.Dispose();
                    return;
                }

                await ch.StartNotifyAsync(token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested)
                    ob.OnError(ex);
            }
        }, token);

        return () =>
        {
            IDisposable? sub;
            lock (gate)
            {
                disposed = true;
                sub = signalSub;
                signalSub = null;
            }
            cts.Cancel();
            sub?.Dispose();
            cts.Dispose();

            // the link is gone and BlueZ has already ended the session - a StopNotify now could land after the
            // next connection's StartNotify
            if (this.Status != ConnectionState.Connected)
                return;

            // best-effort stop notify
            _ = Task.Run(async () =>
            {
                try
                {
                    var charPath = await this.FindCharacteristicPathAsync(serviceUuid, characteristicUuid, CancellationToken.None).ConfigureAwait(false);
                    var ch = new BluezGattCharacteristic(this.connection, charPath);
                    await ch.StopNotifyAsync().ConfigureAwait(false);
                }
                catch
                {
                    // best effort
                }
            });
        };
    });


    public IObservable<BleCharacteristicInfo> WhenCharacteristicSubscriptionChanged(string serviceUuid, string characteristicUuid)
        => Observable.Never<BleCharacteristicInfo>();


    public IObservable<BleDescriptorInfo> GetDescriptor(string serviceUuid, string characteristicUuid, string descriptorUuid) => this
        .GetDescriptors(serviceUuid, characteristicUuid)
        .Select(descs =>
        {
            var desc = descs.FirstOrDefault(x => BluezUuid.AreEqual(x.Uuid, descriptorUuid));
            return desc ?? throw new InvalidOperationException($"Descriptor '{descriptorUuid}' not found");
        });


    public IObservable<IReadOnlyList<BleDescriptorInfo>> GetDescriptors(string serviceUuid, string characteristicUuid) => this.operations.QueueToObservable(async ct =>
    {
        var charPath = await this.FindCharacteristicPathAsync(serviceUuid, characteristicUuid, ct).ConfigureAwait(false);
        var descriptors = await this.DiscoverGattDescriptorsAsync(charPath, ct).ConfigureAwait(false);
        var serviceInfo = new BleServiceInfo(serviceUuid);
        var charFlags = await new BluezGattCharacteristic(this.connection, charPath).GetFlagsAsync(ct).ConfigureAwait(false);
        var charInfo = new BleCharacteristicInfo(serviceInfo, characteristicUuid, false, BluezGattCharacteristic.FlagsToProperties(charFlags));

        return (IReadOnlyList<BleDescriptorInfo>)descriptors
            .Select(d => new BleDescriptorInfo(charInfo, d.uuid))
            .ToList();
    });


    public IObservable<BleDescriptorResult> ReadDescriptor(string serviceUuid, string characteristicUuid, string descriptorUuid) => this.operations.QueueToObservable(async ct =>
    {
        var descPath = await this.FindDescriptorPathAsync(serviceUuid, characteristicUuid, descriptorUuid, ct).ConfigureAwait(false);
        var desc = new BluezGattDescriptor(this.connection, descPath);
        var data = await desc.ReadValueAsync(ct).ConfigureAwait(false);

        var charPath = await this.FindCharacteristicPathAsync(serviceUuid, characteristicUuid, ct).ConfigureAwait(false);
        var charFlags = await new BluezGattCharacteristic(this.connection, charPath).GetFlagsAsync(ct).ConfigureAwait(false);
        var charInfo = new BleCharacteristicInfo(new BleServiceInfo(serviceUuid), characteristicUuid, false, BluezGattCharacteristic.FlagsToProperties(charFlags));

        return new BleDescriptorResult(
            new BleDescriptorInfo(charInfo, descriptorUuid),
            data
        );
    });


    public IObservable<BleDescriptorResult> WriteDescriptor(string serviceUuid, string characteristicUuid, string descriptorUuid, byte[] data) => this.operations.QueueToObservable(async ct =>
    {
        var descPath = await this.FindDescriptorPathAsync(serviceUuid, characteristicUuid, descriptorUuid, ct).ConfigureAwait(false);
        var desc = new BluezGattDescriptor(this.connection, descPath);
        await desc.WriteValueAsync(data, ct).ConfigureAwait(false);

        var charPath = await this.FindCharacteristicPathAsync(serviceUuid, characteristicUuid, ct).ConfigureAwait(false);
        var charFlags = await new BluezGattCharacteristic(this.connection, charPath).GetFlagsAsync(ct).ConfigureAwait(false);
        var charInfo = new BleCharacteristicInfo(new BleServiceInfo(serviceUuid), characteristicUuid, false, BluezGattCharacteristic.FlagsToProperties(charFlags));

        return new BleDescriptorResult(
            new BleDescriptorInfo(charInfo, descriptorUuid),
            data
        );
    });


    internal void ReceiveConnectionChange(bool connected)
    {
        this.SetStatus(connected ? ConnectionState.Connected : ConnectionState.Disconnected);
        this.logger.DeviceConnectionChanged(this.device.ObjectPath, connected);
    }


    async Task<List<(string path, string uuid)>> DiscoverGattServicesAsync(CancellationToken ct)
    {
        var msg = this.connection.CreateMethodCall(
            BluezConstants.Service,
            "/",
            BluezConstants.ObjectManagerInterface,
            "GetManagedObjects"
        );

        return await this.connection.CallAsync(
            msg,
            (Message reply, object? state) =>
            {
                var devicePath = (string)state!;
                var result = new List<(string path, string uuid)>();
                var reader = reply.GetBodyReader();

                var objectsEnd = reader.ReadArrayStart(DBusType.DictEntry);
                while (reader.HasNext(objectsEnd))
                {
                    var path = (string)reader.ReadObjectPath();
                    var interfacesEnd = reader.ReadArrayStart(DBusType.DictEntry);
                    while (reader.HasNext(interfacesEnd))
                    {
                        var iface = reader.ReadString();
                        var propsEnd = reader.ReadArrayStart(DBusType.DictEntry);

                        if (iface == BluezConstants.GattServiceInterface && path.StartsWith(devicePath))
                        {
                            string? uuid = null;
                            while (reader.HasNext(propsEnd))
                            {
                                var propName = reader.ReadString();
                                if (propName == "UUID")
                                    uuid = reader.ReadStringVariant();
                                else
                                {
                                    reader.SkipVariant();
                                }
                            }
                            if (uuid != null)
                                result.Add((path, uuid));
                        }
                        else
                        {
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
            readerState: this.device.ObjectPath
        ).ConfigureAwait(false);
    }


    async Task<List<(string path, string uuid, bool notifying, CharacteristicProperties properties)>> DiscoverGattCharacteristicsAsync(string servicePath, CancellationToken ct)
    {
        var msg = this.connection.CreateMethodCall(
            BluezConstants.Service,
            "/",
            BluezConstants.ObjectManagerInterface,
            "GetManagedObjects"
        );

        return await this.connection.CallAsync(
            msg,
            (Message reply, object? state) =>
            {
                var svcPath = (string)state!;
                var result = new List<(string path, string uuid, bool notifying, CharacteristicProperties properties)>();
                var reader = reply.GetBodyReader();

                var objectsEnd = reader.ReadArrayStart(DBusType.DictEntry);
                while (reader.HasNext(objectsEnd))
                {
                    var path = (string)reader.ReadObjectPath();
                    var interfacesEnd = reader.ReadArrayStart(DBusType.DictEntry);
                    while (reader.HasNext(interfacesEnd))
                    {
                        var iface = reader.ReadString();
                        var propsEnd = reader.ReadArrayStart(DBusType.DictEntry);

                        if (iface == BluezConstants.GattCharacteristicInterface && path.StartsWith(svcPath))
                        {
                            string? uuid = null;
                            bool notifying = false;
                            string[] flags = Array.Empty<string>();

                            while (reader.HasNext(propsEnd))
                            {
                                var propName = reader.ReadString();
                                switch (propName)
                                {
                                    case "UUID":
                                        uuid = reader.ReadStringVariant();
                                        break;
                                    case "Notifying":
                                        notifying = reader.ReadBoolVariant();
                                        break;
                                    case "Flags":
                                        flags = reader.ReadStringArrayVariant();
                                        break;
                                    default:
                                        reader.SkipVariant();
                                        break;
                                }
                            }
                            if (uuid != null)
                                result.Add((path, uuid, notifying, BluezGattCharacteristic.FlagsToProperties(flags)));
                        }
                        else
                        {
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
            readerState: servicePath
        ).ConfigureAwait(false);
    }


    async Task<List<(string path, string uuid)>> DiscoverGattDescriptorsAsync(string characteristicPath, CancellationToken ct)
    {
        var msg = this.connection.CreateMethodCall(
            BluezConstants.Service,
            "/",
            BluezConstants.ObjectManagerInterface,
            "GetManagedObjects"
        );

        return await this.connection.CallAsync(
            msg,
            (Message reply, object? state) =>
            {
                var charPath = (string)state!;
                var result = new List<(string path, string uuid)>();
                var reader = reply.GetBodyReader();

                var objectsEnd = reader.ReadArrayStart(DBusType.DictEntry);
                while (reader.HasNext(objectsEnd))
                {
                    var path = (string)reader.ReadObjectPath();
                    var interfacesEnd = reader.ReadArrayStart(DBusType.DictEntry);
                    while (reader.HasNext(interfacesEnd))
                    {
                        var iface = reader.ReadString();
                        var propsEnd = reader.ReadArrayStart(DBusType.DictEntry);

                        if (iface == BluezConstants.GattDescriptorInterface && path.StartsWith(charPath))
                        {
                            string? uuid = null;
                            while (reader.HasNext(propsEnd))
                            {
                                var propName = reader.ReadString();
                                if (propName == "UUID")
                                    uuid = reader.ReadStringVariant();
                                else
                                {
                                    reader.SkipVariant();
                                }
                            }
                            if (uuid != null)
                                result.Add((path, uuid));
                        }
                        else
                        {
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
            readerState: characteristicPath
        ).ConfigureAwait(false);
    }


    async Task<string> FindCharacteristicPathAsync(string serviceUuid, string characteristicUuid, CancellationToken ct)
    {
        var services = await this.DiscoverGattServicesAsync(ct).ConfigureAwait(false);
        var service = services.FirstOrDefault(s => BluezUuid.AreEqual(s.uuid, serviceUuid));
        if (service.path == null)
            throw new InvalidOperationException($"Service '{serviceUuid}' not found");

        var chars = await this.DiscoverGattCharacteristicsAsync(service.path, ct).ConfigureAwait(false);
        var ch = chars.FirstOrDefault(c => BluezUuid.AreEqual(c.uuid, characteristicUuid));
        if (ch.path == null)
            throw new InvalidOperationException($"Characteristic '{characteristicUuid}' not found in service '{serviceUuid}'");

        return ch.path;
    }


    async Task<string> FindDescriptorPathAsync(string serviceUuid, string characteristicUuid, string descriptorUuid, CancellationToken ct)
    {
        var charPath = await this.FindCharacteristicPathAsync(serviceUuid, characteristicUuid, ct).ConfigureAwait(false);
        var descs = await this.DiscoverGattDescriptorsAsync(charPath, ct).ConfigureAwait(false);
        var desc = descs.FirstOrDefault(d => BluezUuid.AreEqual(d.uuid, descriptorUuid));
        if (desc.path == null)
            throw new InvalidOperationException($"Descriptor '{descriptorUuid}' not found");

        return desc.path;
    }
}
