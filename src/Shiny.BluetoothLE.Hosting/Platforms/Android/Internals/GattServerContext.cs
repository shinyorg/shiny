using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reactive;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using Android.Bluetooth;
using Android.Content;
using Shiny.BluetoothLE.Hosting.Infrastructure;
using AGattStatus = Android.Bluetooth.GattStatus;

namespace Shiny.BluetoothLE.Hosting.Internals;


public class GattServerContext : BluetoothGattServerCallback
{
    public GattServerContext(AndroidPlatform platform)
    {
        this.Platform = platform;
        this.Manager = platform.GetSystemService<BluetoothManager>(Context.BluetoothService);
    }


    public AndroidPlatform Platform { get; }
    public BluetoothManager Manager { get; }


    BluetoothGattServer server;
    public BluetoothGattServer Server
    {
        get
        {
            this.server ??= this.Manager.OpenGattServer(this.Platform.AppContext, this)!;
            return this.server!;
        }
    }


    public void CloseServer()
    {
        this.server?.Close();
        this.server = null!;
        this.preparedWrites.Clear();
        this.ServerClosed.OnNext(Unit.Default);
    }


    /// <summary>
    /// Fires when the GATT server is closed - anything waiting on a server callback will never get one.
    /// </summary>
    public Subject<Unit> ServerClosed { get; } = new();


    readonly ConcurrentDictionary<string, SemaphoreSlim> notificationGates = new();

    /// <summary>
    /// Android allows one notification in flight per remote device across the whole server; the next has to
    /// wait for OnNotificationSent.
    /// </summary>
    public SemaphoreSlim GetNotificationGate(BluetoothDevice device)
        => this.notificationGates.GetOrAdd(device.Address!, _ => new SemaphoreSlim(1, 1));


    public Subject<CharacteristicReadEventArgs> CharacteristicRead { get; } = new();
    public override void OnCharacteristicReadRequest(BluetoothDevice device,
                                                     int requestId,
                                                     int offset,
                                                     BluetoothGattCharacteristic characteristic)
        => this.CharacteristicRead.OnNext(new CharacteristicReadEventArgs(device, characteristic, requestId, offset));

    public Subject<CharacteristicWriteEventArgs> CharacteristicWrite { get; } = new();
    public override void OnCharacteristicWriteRequest(BluetoothDevice device,
                                                      int requestId,
                                                      BluetoothGattCharacteristic characteristic,
                                                      bool preparedWrite,
                                                      bool responseNeeded,
                                                      int offset,
                                                      byte[] value)
        => this.CharacteristicWrite.OnNext(new CharacteristicWriteEventArgs(characteristic, device, requestId, offset, preparedWrite, responseNeeded, value));


    public Subject<DescriptorReadEventArgs> DescriptorRead { get; } = new();
    public override void OnDescriptorReadRequest(BluetoothDevice device, int requestId, int offset, BluetoothGattDescriptor descriptor)
        => this.DescriptorRead.OnNext(new DescriptorReadEventArgs(descriptor, device, requestId, offset));


    public Subject<DescriptorWriteEventArgs> DescriptorWrite { get; } = new();
    public override void OnDescriptorWriteRequest(BluetoothDevice device,
                                                  int requestId,
                                                  BluetoothGattDescriptor descriptor,
                                                  bool preparedWrite,
                                                  bool responseNeeded,
                                                  int offset,
                                                  byte[] value)
        => this.DescriptorWrite.OnNext(new DescriptorWriteEventArgs(descriptor, device, requestId, offset, preparedWrite, responseNeeded, value));


    public Subject<ConnectionStateChangeEventArgs> ConnectionStateChanged { get; } = new();
    public override void OnConnectionStateChange(BluetoothDevice device, ProfileState status, ProfileState newState)
    {
        if (newState == ProfileState.Disconnected && device.Address != null)
        {
            this.mtus.TryRemove(device.Address, out _);
            this.preparedWrites.TryRemove(device.Address, out _);
        }

        this.ConnectionStateChanged.OnNext(new ConnectionStateChangeEventArgs(device, status, newState));
    }


    public Subject<NotificationSentEventArgs> NotificationSent { get; } = new();
    public override void OnNotificationSent(BluetoothDevice peripheral, AGattStatus status)
        => this.NotificationSent.OnNext(new NotificationSentEventArgs(peripheral, status));


    // centrals usually negotiate the MTU straight after connecting - before they read, write or
    // subscribe - so it is remembered per device for the peripherals created after it
    readonly ConcurrentDictionary<string, int> mtus = new();

    /// <summary>
    /// The usable payload size (negotiated MTU less the ATT header) for a connected central.
    /// </summary>
    public int GetPayloadSize(BluetoothDevice device)
        => device.Address != null && this.mtus.TryGetValue(device.Address, out var mtu)
            ? mtu - BleConstants.AttHeaderSize
            : BleConstants.DefaultPayloadSize;


    public Subject<MtuChangedEventArgs> MtuChanged { get; } = new();
    public override void OnMtuChanged(BluetoothDevice peripheral, int mtu)
    {
        base.OnMtuChanged(peripheral, mtu);
        if (peripheral.Address != null)
            this.mtus[peripheral.Address] = mtu;

        this.MtuChanged.OnNext(new MtuChangedEventArgs(peripheral, mtu));
    }


    // ---- long (queued) writes ----------------------------------------------------------------
    // A write longer than the MTU arrives as prepare requests (preparedWrite = true) followed by one OnExecuteWrite.
    // The prepares are queued per central and applied on execute; OnExecuteWrite was not overridden at all, so the
    // execute was never answered and the central timed out (iOS does this on its own for writes up to 512 bytes)
    readonly ConcurrentDictionary<string, PreparedWriteQueue<IPreparedWriteTarget>> preparedWrites = new();


    /// <summary>
    /// Queues one prepare request for the central. False means it reaches past the longest value an attribute can
    /// have, and the caller answers it with an error.
    /// </summary>
    public bool QueuePreparedWrite(BluetoothDevice device, IPreparedWriteTarget target, int offset, byte[] value)
    {
        var queue = this.preparedWrites.GetOrAdd(device.Address!, _ => new());
        lock (queue)
            return queue.Add(target, offset, value);
    }


    public override void OnExecuteWrite(BluetoothDevice device, int requestId, bool execute)
        => _ = this.ExecutePreparedWrites(device, requestId, execute);


    async Task ExecutePreparedWrites(BluetoothDevice device, int requestId, bool execute)
    {
        // async void territory - whatever happens, the execute request gets exactly one response
        var status = GattStatus.Success;
        try
        {
            IReadOnlyList<PreparedWrite<IPreparedWriteTarget>> writes = [];
            if (device.Address != null && this.preparedWrites.TryRemove(device.Address, out var queue))
            {
                lock (queue)
                    writes = queue.Drain();
            }

            // a cancel (execute = false) discards everything that was queued
            if (execute)
            {
                foreach (var write in writes)
                {
                    var result = await write.Target.ExecutePreparedWrite(device, write.Offset, write.Value).ConfigureAwait(false);
                    if (status == GattStatus.Success)
                        status = result;
                }
            }
        }
        catch
        {
            status = GattStatus.Failure;
        }

        try
        {
            this.server?.SendResponse(device, requestId, status, 0, null!);
        }
        catch
        {
            // the central may already be gone
        }
    }


    public Subject<(GattStatus Status, BluetoothGattService Service)> WhenServiceAdded { get; } = new();
    public override void OnServiceAdded(GattStatus status, BluetoothGattService service) => this.WhenServiceAdded.OnNext((status, service));
}


/// <summary>
/// A characteristic that takes long (queued) writes - applied once the central executes them.
/// </summary>
public interface IPreparedWriteTarget
{
    Task<GattStatus> ExecutePreparedWrite(BluetoothDevice device, int offset, byte[] value);
}
