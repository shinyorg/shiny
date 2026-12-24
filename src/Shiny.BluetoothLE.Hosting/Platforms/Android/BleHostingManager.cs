using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Threading;
using System.Threading.Tasks;
using Android.Bluetooth;
using Android.Bluetooth.LE;
using Android.OS;
using Java.Util;
using Shiny.BluetoothLE.Hosting.Infrastructure;
using Shiny.BluetoothLE.Hosting.Internals;
using static Android.Manifest;
using Shiny.BluetoothLE.Infrastructure;

namespace Shiny.BluetoothLE.Hosting;


public partial class BleHostingManager(AndroidPlatform platform) : IBleHostingManager
{
    readonly Dictionary<string, GattService> services = new();
    readonly GattServerContext context = new(platform);
    readonly SemaphoreSlim serviceLock = new(1, 1);
    AdvertisementCallbacks? adCallbacks;


    public AccessState AdvertisingAccessStatus
    {
        get
        {
            if (!OperatingSystem.IsAndroidVersionAtLeast(23))
                return AccessState.NotSupported;

            var status = AccessState.Available;
            if (OperatingSystem.IsAndroidVersionAtLeast(31))
                status = this.context.Platform.GetCurrentPermissionStatus(Permission.BluetoothAdvertise);

            if (status == AccessState.Available)
                status = this.context.Manager.GetAccessState();

            return status;
        }
    }


    public AccessState GattAccessStatus
    {
        get
        {
            if (!OperatingSystem.IsAndroidVersionAtLeast(23))
                return AccessState.NotSupported;

            var status = AccessState.Available;
            if (OperatingSystem.IsAndroidVersionAtLeast(31))
                status = this.context.Platform.GetCurrentPermissionStatus(Permission.BluetoothConnect);

            if (status == AccessState.Available)
                status = this.context.Manager.GetAccessState();

            return status;
        }
    }


    public async Task<AccessState> RequestAccess(bool advertise = true, bool connect = true)
    {
        if (!advertise && !connect)
            throw new ArgumentException("You must request at least 1 permission");

        if (!OperatingSystem.IsAndroidVersionAtLeast(23))
            return AccessState.NotSupported; //throw new InvalidOperationException("BLE Advertiser needs API Level 23+");

        var current = this.context.Manager.GetAccessState();
        if (current != AccessState.Available && current != AccessState.Unknown)
            return current;

        if (OperatingSystem.IsAndroidVersionAtLeast(31))
        {
            var perms = new List<string>();
            if (advertise)
                perms.Add(Permission.BluetoothAdvertise);

            if (connect)
                perms.Add(Permission.BluetoothConnect);

            var result = await this.context.Platform.RequestPermissions(perms.ToArray());
            if (!result.IsSuccess())
                return AccessState.Denied;
        }
        return AccessState.Available;
    }


    public bool IsAdvertising => this.adCallbacks != null;
    public IReadOnlyList<IGattService> Services
    {
        get
        {
            // AddService writes the dictionary from the thread pool - every access takes its lock
            lock (this.services)
                return this.services.Values.Cast<IGattService>().ToArray();
        }
    }


    public async Task<IGattService> AddService(string uuid, bool primary, Action<IGattServiceBuilder> serviceBuilder)
    {
        var service = new GattService(this.context, uuid, primary);
        serviceBuilder(service);

        // Android adds one service at a time: until OnServiceAdded reports the last one, BluetoothGattServer.addService
        // refuses the next, so adding several services back to back failed. Adds are queued and each waits for its callback
        await this.serviceLock.WaitAsync().ConfigureAwait(false);
        BluetoothGattServer? addedTo = null;
        try
        {
            // checked before the native add: a duplicate used to be published, then refused by the dictionary, and
            // stayed on the GATT server with no handlers - every request to it went unanswered
            lock (this.services)
            {
                if (this.services.ContainsKey(uuid))
                    throw new InvalidOperationException($"A service with UUID '{uuid}' has already been added");
            }

            // ClearServices closes the server under an add - the callback then never comes, so the wait ends there too
            var closed = this.context
                .ServerClosed
                .Take(1)
                .SelectMany(_ => System.Reactive.Linq.Observable.Throw<(GattStatus Status, BluetoothGattService Service)>(
                    new InvalidOperationException($"The GATT server was closed while service '{uuid}' was being added")
                ));

            var task = this.context
                .WhenServiceAdded
                .Where(x => x.Service.Uuid?.Equals(service.Native.Uuid) ?? false)
                .Take(1)
                .Amb(closed)
                .Timeout(TimeSpan.FromSeconds(5))
                .ToTask();

            var server = this.context.Server;
            if (!server.AddService(service.Native))
                throw new InvalidOperationException("Service operation did not complete - look at logs");

            addedTo = server;
            var (status, _) = await task.ConfigureAwait(false);
            if (status != GattStatus.Success)
                throw new InvalidOperationException($"Android could not add service '{uuid}' - status {status}");

            lock (this.services)
                this.services.Add(uuid, service);
        }
        catch
        {
            // a timed out or failed add may still be (or become) published - take it off the server it went to, or it
            // stays there with no handlers
            if (addedTo != null)
            {
                try
                {
                    addedTo.RemoveService(service.Native);
                }
                catch
                {
                    // the server may have been closed meanwhile
                }
            }
            service.Dispose();
            throw;
        }
        finally
        {
            this.serviceLock.Release();
        }
        return service;
    }


    public void ClearServices()
    {
        // Cleanup disposes what is in the dictionary - clearing it first skipped that, so every service's
        // subscriptions outlived it
        this.context.Server.ClearServices();
        this.Cleanup();
    }


    public void RemoveService(string serviceUuid)
    {
        var uuid = UUID.FromString(serviceUuid);
        GattService? removed;
        bool empty;
        lock (this.services)
        {
            this.services.Remove(serviceUuid, out removed);
            empty = this.services.Count == 0;
        }

        var native = removed?.Native ?? this.context.Server.Services?.FirstOrDefault(x => x.Uuid?.Equals(uuid) ?? false);
        if (native != null)
            this.context.Server.RemoveService(native);

        removed?.Dispose();
        if (empty)
            this.Cleanup();
    }


    public async Task StartAdvertising(AdvertisementOptions? options = null)
    {
        if (this.IsAdvertising)
            throw new InvalidOperationException("Advertisement is already running");
        
        options ??= new();

        // Android adds the flags structure to connectable advertisements; the local name is set on the adapter, not
        // put in the packet
        AdvertisementPacket.EnsureFits(options, new PacketLayout(Flags: options.IsConnectable, TxPower: true));

        var settings = new AdvertiseSettings.Builder()!
            .SetAdvertiseMode(AdvertiseMode.Balanced)!
            .SetConnectable(options.IsConnectable)!;

        var data = new AdvertiseData.Builder()!
            .SetIncludeTxPowerLevel(options.IncludeTxPower)!;

        foreach (var uuid in options.ServiceUuids)
        {
            var nativeUuid = UUID.FromString(uuid);
            var parcel = new ParcelUuid(nativeUuid);
            data = data!.AddServiceUuid(parcel);
        }

        foreach (var sd in options.ServiceData)
        {
            var parcel = new ParcelUuid(UUID.FromString(sd.Uuid));
            data = data!.AddServiceData(parcel, sd.Data);
        }

        if (options.ManufacturerData != null)
            data = data!.AddManufacturerData(options.ManufacturerData.CompanyId, options.ManufacturerData.Data);

        // Android can't advertise a name of the app's choosing - only the device's own Bluetooth name. It goes in the scan
        // response (outside the 31 bytes above), so a scanner sees who is advertising. The adapter used to be renamed to
        // LocalName instead, which renamed the user's phone in Bluetooth settings and still left the advertisement nameless.
        // Only when it fits: a scan response holds 31 bytes too, and Google's Nearby Connections renames the adapter to its
        // encoded endpoint info (80+ characters) while it advertises - that name failed the whole advertisement (DataTooLarge).
        var deviceName = this.context.Platform.GetBluetoothAdapter()?.Name;
        var scanResponse = options.LocalName == null || deviceName == null || System.Text.Encoding.UTF8.GetByteCount(deviceName) + 2 > 31
            ? null
            : new AdvertiseData.Builder()!.SetIncludeDeviceName(true)!;

        await this.DoAdvertise(settings, data, scanResponse);
    }


    public void StopAdvertising()
    {
        if (!this.IsAdvertising)
            return;
        
        var adapter = this.context.Platform.GetBluetoothAdapter()!;
        adapter.BluetoothLeAdvertiser!.StopAdvertising(this.adCallbacks);
        this.adCallbacks = null;
    }


    public async Task<L2CapInstance> OpenL2Cap(bool secure, Action<L2CapChannel> onOpen)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(29))
            throw new InvalidOperationException("L2Cap hosting requires Android API 29+");

        (await this.RequestAccess()).Assert();

        var ad = this.context.Platform.GetBluetoothAdapter()
            ?? throw new InvalidOperationException("No Bluetooth adapter available");

        var serverSocket = secure
            ? ad.ListenUsingL2capChannel()
            : ad.ListenUsingInsecureL2capChannel();

        var psm = Convert.ToUInt16(serverSocket!.Psm);
        var cts = new CancellationTokenSource();

        // giving up closes the server socket and faults Completion, so a holder of the PSM can open a new one
        var completion = AcceptLoop.Start(
            () =>
            {
                var socket = serverSocket.Accept();
                if (socket == null || cts.IsCancellationRequested)
                {
                    socket?.Dispose();
                    return false;
                }

                try
                {
                    onOpen(new L2CapChannel(
                        psm,
                        socket.RemoteDevice?.Address ?? string.Empty,
                        data => ObservableTask.FromAsync(ct => socket.OutputStream!.WriteAsync(data, 0, data.Length, ct)),
                        socket.ListenForData(),
                        () => socket.Dispose()
                    ));
                }
                catch (Exception ex)
                {
                    // a throwing channel handler is not a failure of the listener - keep accepting
                    System.Diagnostics.Debug.WriteLine($"L2Cap channel handler threw on PSM {psm}: {ex}");
                    socket.Dispose();
                }
                return true;
            },
            (ex, failures, givingUp) => System.Diagnostics.Debug.WriteLine(
                givingUp
                    ? $"L2Cap accept on PSM {psm} failed {failures} times in a row - no longer accepting: {ex}"
                    : $"Error accepting L2Cap connection on PSM {psm}: {ex}"
            ),
            () => serverSocket.Dispose(),
            cts.Token
        );

        return new L2CapInstance(
            psm,
            () =>
            {
                cts.Cancel();
                serverSocket.Dispose();
            },
            completion
        );
    }

    public Task AdvertiseBeacon(Guid uuid, ushort major, ushort minor, sbyte? txpower = null)
    {
        var settings = new AdvertiseSettings.Builder()!
            .SetAdvertiseMode(AdvertiseMode.LowPower)!
            .SetTimeout(0)!
            .SetTxPowerLevel(AdvertiseTx.PowerMedium)!
            .SetConnectable(false)!;

        var data = new AdvertiseData.Builder()!;

        // Every multi-byte field in an iBeacon payload is big-endian. This used to build the packet
        // from Guid.ToByteArray() and BitConverter.GetBytes(), both of which are little-endian here,
        // so the UUID's first three fields and both the major and minor went out byte-swapped and no
        // receiver could match the beacon. It also prefixed 0xBE 0xAC - AltBeacon's identifier -
        // where iBeacon wants 0x02 0x15.
        var bytes = IBeaconPacket.Build(uuid, major, minor, txpower ?? IBeaconPacket.DefaultTxPower);
        data.AddManufacturerData(IBeaconPacket.AppleCompanyId, bytes);

        return this.DoAdvertise(settings, data);
    }


    void Cleanup()
    {
        List<GattService> removed;
        lock (this.services)
        {
            removed = this.services.Values.ToList();
            this.services.Clear();
        }

        foreach (var service in removed)
            service.Dispose();

        this.context.CloseServer();
    }


    async Task DoAdvertise(AdvertiseSettings.Builder settings, AdvertiseData.Builder data, AdvertiseData.Builder? scanResponse = null)
    {
        // AdvertiseBeacon came through here without the check StartAdvertising makes, replacing the callbacks of a
        // running advertisement - which StopAdvertising then could no longer stop
        if (this.IsAdvertising)
            throw new InvalidOperationException("Advertisement is already running");

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbacks = new AdvertisementCallbacks(
            () => tcs.TrySetResult(true),
            ex => tcs.TrySetException(ex)
        );
        this.adCallbacks = callbacks;

        try
        {
            var advertiser = this.context
                .Platform
                .GetBluetoothAdapter()!
                .BluetoothLeAdvertiser!;

            if (scanResponse == null)
                advertiser.StartAdvertising(settings.Build(), data.Build(), callbacks);
            else
                advertiser.StartAdvertising(settings.Build(), data.Build(), scanResponse.Build(), callbacks);

            await tcs.Task.ConfigureAwait(false);
        }
        catch
        {
            // a failed start left the callbacks set, so IsAdvertising stayed true and every later start was refused
            if (ReferenceEquals(this.adCallbacks, callbacks))
                this.adCallbacks = null;

            throw;
        }
    }
}
