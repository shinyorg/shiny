using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using Foundation;
using CoreBluetooth;
using CoreLocation;
using Shiny.BluetoothLE.Hosting.Infrastructure;

namespace Shiny.BluetoothLE.Hosting;


public partial class BleHostingManager : IBleHostingManager
{
    CBPeripheralManager manager;
    protected CBPeripheralManager Manager
    {
        get
        {
            if (this.manager == null)
            {
                this.manager = new();
                this.manager.WriteRequestsReceived += this.OnWriteRequests;
            }
            return this.manager;
        }
    }

    public AccessState AdvertisingAccessStatus => CBPeripheralManager.Authorization switch
    {
        CBManagerAuthorization.NotDetermined => AccessState.Unknown,
        CBManagerAuthorization.Denied => AccessState.Denied,
        // Restricted (parental controls, MDM) had no arm, so reading the status threw SwitchExpressionException
        CBManagerAuthorization.Restricted => AccessState.Restricted,
        CBManagerAuthorization.AllowedAlways => ToStatus(this.Manager.State),
        _ => AccessState.Unknown
    };

    // only one state on iOS/Mac
    public AccessState GattAccessStatus => this.AdvertisingAccessStatus;

    readonly Dictionary<string, GattService> services = new();


    // didPublishL2CAPChannel doesn't say which publish it answers, so two at once could both take the first PSM
    readonly SemaphoreSlim publishLane = new(1);

    async Task<ushort> PublishL2Cap(CBPeripheralManager manager, bool secure)
    {
        await this.publishLane.WaitAsync().ConfigureAwait(false);
        var tcs = new TaskCompletionSource<ushort>();

        var handler = new EventHandler<CBPeripheralManagerL2CapChannelOperationEventArgs>((sender, args) =>
        {
            if (args.Error == null)
            {
                tcs.TrySetResult(args.Psm);
            }
            else
            {
                tcs.TrySetException(new InvalidOperationException(args.Error.Description));
            }
        });
        manager.DidPublishL2CapChannel += handler;

        try
        {
            manager.PublishL2CapChannel(secure);
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            manager.DidPublishL2CapChannel -= handler;
            this.publishLane.Release();
        }
    }


    // CoreBluetooth accepts connections only on the first PSM a peripheral manager publishes: a second publish on the same
    // manager succeeds and hands back a PSM, but a central connecting to it is refused ("No resources available" on
    // Android, "Unknown error" on Apple). So each L2CAP server after the first gets a peripheral manager of its own.
    readonly object l2capGate = new();
    bool mainManagerHasL2Cap;

    async Task<CBPeripheralManager> L2CapManager()
    {
        lock (this.l2capGate)
        {
            if (!this.mainManagerHasL2Cap)
            {
                this.mainManagerHasL2Cap = true;
                return this.Manager;
            }
        }

        var own = new CBPeripheralManager();
        if (ToStatus(own.State) == AccessState.Unknown)
        {
            var powered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var handler = new EventHandler((_, _) =>
            {
                if (ToStatus(own.State) != AccessState.Unknown)
                    powered.TrySetResult(true);
            });
            own.StateUpdated += handler;
            try
            {
                if (ToStatus(own.State) == AccessState.Unknown)
                    await powered.Task.ConfigureAwait(false);
            }
            finally
            {
                own.StateUpdated -= handler;
            }
        }
        ToStatus(own.State).Assert();
        return own;
    }


    void ReleaseL2CapManager(CBPeripheralManager manager)
    {
        if (ReferenceEquals(manager, this.manager))
        {
            lock (this.l2capGate)
                this.mainManagerHasL2Cap = false;
        }
        else
        {
            manager.Dispose();
        }
    }


    public bool IsAdvertising => this.Manager.Advertising;
    public Task StartAdvertising(AdvertisementOptions? options = null)
    {
        options ??= new AdvertisementOptions();

        // CoreBluetooth's startAdvertising reads only CBAdvertisementDataLocalNameKey and
        // CBAdvertisementDataServiceUUIDsKey - anything else in the dictionary is dropped without
        // an error. Failing loudly beats advertising a payload that silently never goes out.
        if (options.ServiceData.Count > 0)
            throw new NotSupportedException("Apple platforms cannot advertise service data - CoreBluetooth only accepts a local name and service UUIDs. Eddystone broadcasting is not possible on iOS, Mac Catalyst or macOS.");

        if (options.ManufacturerData != null)
            throw new NotSupportedException("Apple platforms cannot advertise manufacturer data - use AdvertiseBeacon for iBeacon, which CoreBluetooth exposes through a dedicated key.");

        // CoreBluetooth would move the UUIDs that do not fit into its overflow area, which only an iOS device scanning
        // for them by UUID can see - fail instead. The local name goes in the scan response (or is truncated).
#if MACOS
        // the Mac advertises the name in the packet, not the scan response
        AdvertisementPacket.EnsureFits(options, new PacketLayout(Flags: true, TxPower: false, NameInPacket: true));
#else
        AdvertisementPacket.EnsureFits(options, new PacketLayout(Flags: true, TxPower: false));
#endif

        var opts = new StartAdvertisingOptions();
        if (options.LocalName != null)
            opts.LocalName = options.LocalName;

        if (options.ServiceUuids.Length > 0)
        {
            opts.ServicesUUID = options
                .ServiceUuids
                .Select(CBUUID.FromString)
                .ToArray();
        }
        return this.DoAdvertise(opts.Dictionary);
    }


    public void StopAdvertising() => this.Manager.StopAdvertising();


    public async Task<L2CapInstance> OpenL2Cap(bool secure, Action<L2CapChannel> onOpen)
    {
        (await this.RequestAccess(false, true)).Assert();

        // didOpenL2CAPChannel is raised for every published PSM: without the PSM check, a second server (files and media,
        // say) took every channel too, opened its streams again and read the other server's bytes. No channel arrives
        // before the publish completes - a central can't know the PSM until then - so psm is set by the first one.
        ushort psm = 0;
        var handler = new EventHandler<CBPeripheralManagerOpenL2CapChannelEventArgs>((sender, args) =>
        {
            if (args.Error == null && args.Channel != null && args.Channel.Psm == psm)
                onOpen(args.Channel.ToL2CapChannel());
        });

        var manager = await this.L2CapManager().ConfigureAwait(false);
        manager.DidOpenL2CapChannel += handler;
        try
        {
            psm = await this.PublishL2Cap(manager, secure).ConfigureAwait(false);
        }
        catch
        {
            manager.DidOpenL2CapChannel -= handler;
            this.ReleaseL2CapManager(manager);
            throw;
        }

        // CoreBluetooth keeps the PSM published until it is unpublished, so the listener only ends when disposed
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return new L2CapInstance(
            psm,
            () =>
            {
                manager.UnpublishL2CapChannel(psm);
                manager.DidOpenL2CapChannel -= handler;
                this.ReleaseL2CapManager(manager);
                completion.TrySetResult();
            },
            completion.Task
        );
    }


    public Task AdvertiseBeacon(Guid uuid, ushort major, ushort minor, sbyte? txpower = null)
    {
        NSMutableDictionary data = null!;
#if MACCATALYST || MACOS
        // CLBeaconRegion.GetPeripheralData is unavailable on Mac Catalyst/macOS, so the payload is
        // assembled by hand. kCBAdvDataAppleBeaconKey takes the 21 bytes that follow the 0x02 0x15
        // header - UUID, major, minor, measured power - all big-endian. This used to use
        // Guid.ToByteArray() and BitConverter.GetBytes(), which are little-endian, and shipped a
        // byte-swapped UUID, major and minor.
        var payload = IBeaconPacket.Build(uuid, major, minor, txpower ?? IBeaconPacket.DefaultTxPower);

        data = new NSMutableDictionary();
        data.SetValueForKey(
            NSData.FromArray(payload[2..]),
            new NSString("kCBAdvDataAppleBeaconKey")
        );
#else
        var id = new CLBeaconIdentityConstraint(uuid.ToNSUuid(), major, minor);
        var beacon = new CLBeaconRegion(id, "ShinyBle");
        NSNumber? number = null;
        if (txpower != null)
            number = new NSNumber(txpower.Value);
        //	data	{{     kCBAdvDataAppleBeaconKey = {length = 21, bytes = 0x14fdbc1ba0d1441abd822bd8b49c0ba5000b00deff}; }}	Foundation.NSMutableDictionary
        data = beacon.GetPeripheralData(number); // this returns null on catalyst
#endif
        return this.DoAdvertise(data);
    }


    public async Task<IGattService> AddService(string uuid, bool primary, Action<IGattServiceBuilder> serviceBuilder)
    {
        await this.EnsurePoweredOn().ConfigureAwait(false);

        var service = new GattService(this.Manager, uuid, primary);
        serviceBuilder(service);

        var tcs = new TaskCompletionSource<bool>();
        var handler = new EventHandler<CBPeripheralManagerServiceEventArgs>((sender, args) =>
        {
            if (args.Service.UUID != service.Native.UUID)
                return;

            if (args.Error == null)
                tcs.TrySetResult(true);
            else
                tcs.SetException(new InvalidOperationException("Could not add BLE service - " + args.Error));
        });

        try
        {
            this.Manager.ServiceAdded += handler;
            this.Manager.AddService(service.Native);
            await tcs.Task.ConfigureAwait(false);

            this.services.Add(uuid, service);
        }
        finally
        {
            this.Manager.ServiceAdded -= handler;
        }
        return service;
    }


    public void RemoveService(string serviceUuid)
    {
        if (!this.services.ContainsKey(serviceUuid))
        {
            var native = new CBMutableService(CBUUID.FromString(serviceUuid), false);
            this.Manager.RemoveService(native); // let's try to remove anyhow
        }
        else
        {
            var service = this.services[serviceUuid];
            this.Manager.RemoveService(service.Native);
            service.Dispose();
            this.services.Remove(serviceUuid);
        }
    }


    public void ClearServices()
    {
        foreach (var service in this.services.Values)
        {
            this.Manager.RemoveService(service.Native);
            service.Dispose();
        }
        this.services.Clear();
        this.Manager.RemoveAllServices();
    }


    public IReadOnlyList<IGattService> Services => this.services.Values.Cast<IGattService>().ToList();


    // CoreBluetooth hands every write of one central's batch - several characteristics at once, the parts of a long
    // (queued) write, or several write-without-response packets - to a single didReceiveWriteRequests, and wants
    // exactly one answer: respond(to:withResult:) with the first request and the result for the whole batch. Each
    // characteristic used to subscribe on its own and answer every request it owned, so a long write was answered
    // once per part and a batch several times over.
    async void OnWriteRequests(object? sender, CBATTRequestsEventArgs args)
    {
        var requests = args.Requests;
        if (requests == null || requests.Length == 0)
            return;

        var result = CBATTError.Success;
        try
        {
            var characteristics = this.services
                .Values
                .ToList()
                .SelectMany(x => x.Characteristics)
                .OfType<GattCharacteristic>()
                .ToList();

            var parts = new List<(GattCharacteristic Target, int Offset, byte[] Value)>(requests.Length);
            foreach (var request in requests)
            {
                var target = characteristics.FirstOrDefault(x => x.HandlesWrite(request.Characteristic));
                if (target == null)
                    result = CBATTError.WriteNotPermitted;
                else
                    parts.Add((target, (int)request.Offset, request.Value?.ToArray() ?? []));
            }

            // only the parts of a long write are joined - write-without-response packets each reach the handler, in order
            var writes = result == CBATTError.Success ? WriteBatch.Assemble(parts) : null;
            if (result == CBATTError.Success && writes == null)
                result = CBATTError.InvalidAttributeValueLength;

            // a batch with any bad request is refused whole, as CoreBluetooth asks - none of it is applied
            if (writes != null)
            {
                var central = requests[0].Central;
                // applied in order until a handler refuses its part - the rest of the batch is then left unapplied.
                // ApplyWrite completes once the handler has responded (or finished), so the batch is answered without
                // waiting on work a handler does after calling Respond
                foreach (var write in writes)
                {
                    if (result == CBATTError.Success)
                        result = await write.Target.ApplyWrite(central, write.Offset, write.Value).ConfigureAwait(false);
                }
            }
        }
        catch
        {
            // async void - an exception here would crash the app; answer so the central isn't left waiting
            result = CBATTError.UnlikelyError;
        }

        try
        {
            this.Manager.RespondToRequest(requests[0], result);
        }
        catch
        {
            // the central may already be gone
        }
    }


    public async Task<AccessState> RequestAccess(bool advertise = true, bool connect = true)
    {
        var manager = this.Manager;
        var status = ToStatus(manager.State);
        if (status != AccessState.Unknown)
            return status;

        // the handler goes on BEFORE the state is read again: a state update that landed between the first read and
        // the subscription used to be missed, and RequestAccess then waited for one that never came
        var tcs = new TaskCompletionSource<AccessState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new EventHandler((sender, args) =>
        {
            var current = ToStatus(manager.State);
            if (current != AccessState.Unknown)
                tcs.TrySetResult(current);
        });

        manager.StateUpdated += handler;
        try
        {
            status = ToStatus(manager.State);
            if (status == AccessState.Unknown)
                status = await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            manager.StateUpdated -= handler;
        }
        return status;
    }


    /// <summary>
    /// CBPeripheralManager reports Unknown until its first state callback lands, and commands
    /// issued below PoweredOn are dropped without ever calling back - which left AddService and
    /// StartAdvertising awaiting a completion that never came (issue #1653).  This does not prompt
    /// for anything; it waits out the state handshake and fails loudly when the adapter is not
    /// usable.  Callers still request permissions explicitly via RequestAccess.
    /// </summary>
    async Task EnsurePoweredOn()
        => (await this.RequestAccess().ConfigureAwait(false)).Assert();


    async Task DoAdvertise(NSDictionary parameters)
    {
        await this.EnsurePoweredOn().ConfigureAwait(false);

        if (this.Manager.Advertising)
            throw new InvalidOperationException("Advertising is already active");
        
        var tcs = new TaskCompletionSource<bool>();
        var handler = new EventHandler<NSErrorEventArgs>((sender, args) =>
        {
            if (args.Error == null)
                tcs.SetResult(true);
            else
                tcs.SetException(new ArgumentException(args.Error.LocalizedDescription));
        });

        try
        {
            this.Manager.AdvertisingStarted += handler;
            this.Manager.StartAdvertising(parameters);
            await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            this.Manager.AdvertisingStarted -= handler;
        }
    }

#if XAMARIN
    static AccessState ToStatus(CBPeripheralManagerState state) => state switch
    {
        CBPeripheralManagerState.PoweredOff => AccessState.Disabled,
        CBPeripheralManagerState.Unauthorized => AccessState.Denied,
        CBPeripheralManagerState.Unsupported => AccessState.NotSupported,
        CBPeripheralManagerState.PoweredOn => AccessState.Available,
        //  CBPeripheralManagerState.Resetting, Unknown
        _ => AccessState.Unknown
    };

#else
    static AccessState ToStatus(CBManagerState state) => state switch
    {
        CBManagerState.PoweredOff => AccessState.Disabled,
        CBManagerState.Unauthorized => AccessState.Denied,
        CBManagerState.Unsupported => AccessState.NotSupported,
        CBManagerState.PoweredOn => AccessState.Available,
        //  CBPeripheralManagerState.Resetting, Unknown
        _ => AccessState.Unknown
    };
#endif
}