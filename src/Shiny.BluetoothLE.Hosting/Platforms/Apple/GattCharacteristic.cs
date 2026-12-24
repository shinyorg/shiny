using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoreBluetooth;
using Foundation;
using Shiny.BluetoothLE.Hosting.Infrastructure;

namespace Shiny.BluetoothLE.Hosting;


public class GattCharacteristic : IGattCharacteristic, IGattCharacteristicBuilder, IDisposable
{
    // set by the constructor - an initializer here created a CBPeripheralManager per characteristic that was
    // replaced straight away and never released
    readonly CBPeripheralManager manager;
    readonly PeripheralCache cache = new();

    CBMutableCharacteristic? native;
    Func<CharacteristicSubscription, Task>? onSubscribe;
    Func<WriteRequest, Task>? onWrite;
    Func<ReadRequest, Task<GattResult>>? onRead;

    CBAttributePermissions permissions = 0;
    CBCharacteristicProperties properties = 0;


    public GattCharacteristic(CBPeripheralManager manager, string uuid)
    {
        this.manager = manager;
        this.Uuid = uuid;
    }


    public string Uuid { get; }
    public CharacteristicProperties Properties
    {
        get
        {
            var p = (CharacteristicProperties)(int)this.properties;
            return p;
        }
    }
    
    public IReadOnlyList<IPeripheral> SubscribedCentrals => this.cache.Subscribed;


    public Task Notify(byte[] data, params IPeripheral[] centrals)
        => this.Notify(data, CancellationToken.None, centrals);


    public async Task Notify(byte[] data, CancellationToken cancellationToken, params IPeripheral[] centrals)
    {
        if (this.native == null)
            throw new InvalidOperationException("Characteristic has not been built");

        // CoreBluetooth reads a null central list as "every subscriber" - an explicit list goes to just those centrals
        CBCentral[]? targets = null;
        if (centrals.Length > 0)
        {
            targets = centrals.OfType<Peripheral>().Select(x => x.Central).ToArray();
            if (targets.Length == 0)
                return;
        }

        // UpdateValue returns false when the transmit queue is full, and CoreBluetooth then raises
        // ReadyToUpdateSubscribers once. The handlers are attached BEFORE each attempt so that callback cannot
        // fire in the gap between a failed attempt and the subscription, and a retry that finds the queue
        // full again waits for the next callback rather than dropping the value. A power-down never drains
        // the queue, so the wait also ends when the manager leaves PoweredOn or the token is cancelled (#1657)
        var value = NSData.FromArray(data);
        var sent = false;
        while (!sent)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var readyHandler = new EventHandler((_, _) => ready.TrySetResult());
            var stateHandler = new EventHandler((_, _) =>
            {
                if (this.manager.State != CBManagerState.PoweredOn)
                    ready.TrySetException(NotPoweredOn(this.manager.State));
            });

            this.manager.ReadyToUpdateSubscribers += readyHandler;
            this.manager.StateUpdated += stateHandler;
            try
            {
                using var registration = cancellationToken.Register(() => ready.TrySetCanceled(cancellationToken));
                if (this.manager.State != CBManagerState.PoweredOn)
                    throw NotPoweredOn(this.manager.State);

                sent = this.manager.UpdateValue(value, this.native, targets);
                if (!sent)
                    await ready.Task.ConfigureAwait(false);
            }
            finally
            {
                this.manager.ReadyToUpdateSubscribers -= readyHandler;
                this.manager.StateUpdated -= stateHandler;
            }
        }
    }


    static InvalidOperationException NotPoweredOn(CBManagerState state)
        => new($"Bluetooth is not powered on (state: {state}) - the notification was not sent");


    public IGattCharacteristicBuilder SetNotification(Func<CharacteristicSubscription, Task>? onSubscribe = null, NotificationOptions options = NotificationOptions.Notify)
    {
        this.onSubscribe = onSubscribe;
        options = options.Normalize();
        var enc = options.HasFlag(NotificationOptions.EncryptionRequired);

        if (options.HasFlag(NotificationOptions.Indicate))
        {
            this.properties |= enc
                ? CBCharacteristicProperties.IndicateEncryptionRequired
                : CBCharacteristicProperties.Indicate;
        }

        if (options.HasFlag(NotificationOptions.Notify))
        {
            this.properties |= enc
                ? CBCharacteristicProperties.NotifyEncryptionRequired
                : CBCharacteristicProperties.Notify;
        }
        return this;
    }


    public IGattCharacteristicBuilder SetRead(Func<ReadRequest, Task<GattResult>> onRead, bool encrypted = false)
    {
        this.onRead = onRead;
        this.permissions |= encrypted
            ? CBAttributePermissions.ReadEncryptionRequired
            : CBAttributePermissions.Readable;

        this.properties |= CBCharacteristicProperties.Read;

        return this;
    }


    public IGattCharacteristicBuilder SetWrite(Func<WriteRequest, Task> onWrite, WriteOptions options = WriteOptions.Write)
    {
        this.onWrite = onWrite;
        options = options.Normalize();
        this.permissions |= options.HasFlag(WriteOptions.EncryptionRequired)
            ? CBAttributePermissions.WriteEncryptionRequired
            : CBAttributePermissions.Writeable;

        if (options.HasFlag(WriteOptions.Write))
            this.properties |= CBCharacteristicProperties.Write;

        if (options.HasFlag(WriteOptions.WriteWithoutResponse))
            this.properties |= CBCharacteristicProperties.WriteWithoutResponse;

        if (options.HasFlag(WriteOptions.AuthenticatedSignedWrites))
            this.properties |= CBCharacteristicProperties.AuthenticatedSignedWrites;

        return this;
    }


    public void Build(CBMutableService service)
    {
        // writes are not subscribed here: CoreBluetooth wants one answer per batch of write requests, which may span
        // several characteristics, so BleHostingManager takes the batch and calls ApplyWrite for each of them
        if (this.onRead != null)
            this.manager.ReadRequestReceived += this.OnRead!;

        // subscriptions are tracked even without a hook - SubscribedCentrals and the generated
        // request/response reply both depend on it
        this.manager.CharacteristicSubscribed += this.OnSubscribed!;
        this.manager.CharacteristicUnsubscribed += this.OnUnSubscribed!;

        this.native = new CBMutableCharacteristic(
            CBUUID.FromString(this.Uuid),
            this.properties,
            null,
            this.permissions
        );
        service.Characteristics = ExpandArray(service.Characteristics!, this.native);
    }


    static T[] ExpandArray<T>(T[] array, params T[] items)
    {
        array = array ?? new T[0];
        var newArray = new T[array.Length + items.Length];
        Array.Copy(array, newArray, array.Length);
        Array.Copy(items, 0, newArray, array.Length, items.Length);
        return newArray;
    }


    public void Dispose()
    {
        this.manager.ReadRequestReceived -= this.OnRead!;
        this.manager.CharacteristicSubscribed -= this.OnSubscribed!;
        this.manager.CharacteristicUnsubscribed -= this.OnUnSubscribed!;
    }


    bool IsThis(CBCharacteristic arg) => this.native?.Equals(arg) ?? false;

    async void OnSubChanged(CBPeripheralManagerSubscriptionEventArgs args, bool subscribed)
    {
        if (!this.IsThis(args.Characteristic))
            return;

        var peripheral = this.cache.SetSubscription(args.Central, subscribed);
        if (this.onSubscribe == null)
            return;

        try
        {
            await this.onSubscribe.Invoke(new CharacteristicSubscription(this, peripheral, subscribed));
        }
        catch
        {
            // async void - an exception here would crash the app
        }
    }


    void OnSubscribed(object sender, CBPeripheralManagerSubscriptionEventArgs args) => this.OnSubChanged(args, true);
    void OnUnSubscribed(object sender, CBPeripheralManagerSubscriptionEventArgs args) => this.OnSubChanged(args, false);


    /// <summary>True when this characteristic has a write handler and <paramref name="characteristic"/> is it.</summary>
    internal bool HandlesWrite(CBCharacteristic characteristic) => this.onWrite != null && this.IsThis(characteristic);


    /// <summary>
    /// Runs the write handler for one (assembled) write of a batch. The task completes with the status the handler
    /// chose as soon as it calls <see cref="WriteRequest.Respond"/> - or, if it never does, when it finishes - so the
    /// batch, answered once by BleHostingManager, is not held back by work the handler does after responding.
    /// </summary>
    internal Task<CBATTError> ApplyWrite(CBCentral central, int offset, byte[] value)
    {
        var decided = new TaskCompletionSource<CBATTError>(TaskCreationOptions.RunContinuationsAsynchronously);
        this.RunWriteHandler(central, offset, value, decided);
        return decided.Task;
    }


    async void RunWriteHandler(CBCentral central, int offset, byte[] value, TaskCompletionSource<CBATTError> decided)
    {
        try
        {
            var peripheral = this.cache.GetOrAdd(central);
            await this.onWrite!.Invoke(new WriteRequest(
                this,
                peripheral,
                value,
                offset,
                true,
                x => decided.TrySetResult(ToNative(x))
            )).ConfigureAwait(false);

            decided.TrySetResult(CBATTError.Success);
        }
        catch
        {
            // async void - the handler threw: the batch is answered with a generic error (unless it had already
            // responded) rather than crashing the app
            decided.TrySetResult(CBATTError.UnlikelyError);
        }
    }


    async void OnRead(object sender, CBATTRequestEventArgs args)
    {
        if (!args.Request.Characteristic.Equals(this.native))
            return;

        try
        {
            var peripheral = this.cache.GetOrAdd(args.Request.Central);
            var result = await this.onRead!.Invoke(new ReadRequest(
                this,
                peripheral,
                (int)args.Request.Offset)
            );
            if (result.Status == GattState.Success)
            {
                // a successful read with no data is an empty value - NSData.FromArray(null) threw, and the read was
                // answered UnlikelyError
                args.Request.Value = NSData.FromArray(result.Data ?? []);
                this.manager.RespondToRequest(args.Request, CBATTError.Success);
            }
            else
            {
                // every failure used to go back as InsufficientEncryption, which makes an iOS central start pairing
                this.manager.RespondToRequest(args.Request, ToNative(result.Status));
            }
        }
        catch
        {
            // async void - an exception here would crash the app; answer so the central isn't left waiting
            this.TryRespond(args.Request, CBATTError.UnlikelyError);
        }
    }


    // CBATTError values are the ATT error codes
    internal static CBATTError ToNative(GattState status) => (CBATTError)status.ToAttErrorCode();


    void TryRespond(CBATTRequest request, CBATTError error)
    {
        try
        {
            this.manager.RespondToRequest(request, error);
        }
        catch
        {
            // the request may already be answered or the central gone
        }
    }
}
