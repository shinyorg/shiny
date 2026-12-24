using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Storage.Streams;
using Shiny.BluetoothLE.Hosting.Infrastructure;

namespace Shiny.BluetoothLE.Hosting;


public class GattCharacteristic : IGattCharacteristic, IGattCharacteristicBuilder, IDisposable
{
    GattLocalCharacteristic? native;
    GattCharacteristicProperties properties = 0;
    GattProtectionLevel readProtection = GattProtectionLevel.Plain;
    GattProtectionLevel writeProtection = GattProtectionLevel.Plain;

    Func<ReadRequest, Task<GattResult>>? onRead;
    Func<WriteRequest, Task>? onWrite;
    Func<CharacteristicSubscription, Task>? onSubscribe;

    readonly Dictionary<string, Peripheral> subscribers = new();


    public GattCharacteristic(string uuid) => this.Uuid = uuid;


    public string Uuid { get; }
    public CharacteristicProperties Properties => (CharacteristicProperties)(int)this.properties;
    public IReadOnlyList<IPeripheral> SubscribedCentrals => this.subscribers.Values.Cast<IPeripheral>().ToList();


    public IGattCharacteristicBuilder SetRead(Func<ReadRequest, Task<GattResult>> request, bool encrypted = false)
    {
        this.onRead = request;
        this.properties |= GattCharacteristicProperties.Read;
        if (encrypted)
            this.readProtection = GattProtectionLevel.EncryptionRequired;

        return this;
    }


    public IGattCharacteristicBuilder SetWrite(Func<WriteRequest, Task> request, WriteOptions options = WriteOptions.Write)
    {
        this.onWrite = request;
        options = options.Normalize();

        var enc = options.HasFlag(WriteOptions.EncryptionRequired);
        var auth = options.HasFlag(WriteOptions.AuthenticatedSignedWrites);

        if (enc && auth)
            this.writeProtection = GattProtectionLevel.EncryptionAndAuthenticationRequired;
        else if (enc)
            this.writeProtection = GattProtectionLevel.EncryptionRequired;
        else if (auth)
            this.writeProtection = GattProtectionLevel.AuthenticationRequired;

        if (options.HasFlag(WriteOptions.Write))
            this.properties |= GattCharacteristicProperties.Write;

        if (options.HasFlag(WriteOptions.WriteWithoutResponse))
            this.properties |= GattCharacteristicProperties.WriteWithoutResponse;

        return this;
    }


    public IGattCharacteristicBuilder SetNotification(Func<CharacteristicSubscription, Task>? onSubscribe = null, NotificationOptions options = NotificationOptions.Notify)
    {
        this.onSubscribe = onSubscribe;
        options = options.Normalize();

        if (options.HasFlag(NotificationOptions.Indicate))
            this.properties |= GattCharacteristicProperties.Indicate;

        if (options.HasFlag(NotificationOptions.Notify))
            this.properties |= GattCharacteristicProperties.Notify;

        return this;
    }


    public async Task Build(GattServiceProvider serviceProvider)
    {
        var parameters = new GattLocalCharacteristicParameters
        {
            CharacteristicProperties = this.properties,
            ReadProtectionLevel = this.readProtection,
            WriteProtectionLevel = this.writeProtection
        };

        var uuid = UuidHelper.ToUuid(this.Uuid);
        var result = await serviceProvider.Service.CreateCharacteristicAsync(uuid, parameters);

        if (result.Error != BluetoothError.Success)
            throw new InvalidOperationException($"Failed to create GATT characteristic '{this.Uuid}': {result.Error}");

        this.native = result.Characteristic;

        if (this.onRead != null)
            this.native.ReadRequested += this.OnReadRequested;
        if (this.onWrite != null)
            this.native.WriteRequested += this.OnWriteRequested;
        // subscriptions are tracked even without a hook - SubscribedCentrals and the generated
        // request/response reply both depend on it
        if (this.CanNotify)
            this.native.SubscribedClientsChanged += this.OnSubscribedClientsChanged;
    }


    bool CanNotify =>
        this.properties.HasFlag(GattCharacteristicProperties.Notify) ||
        this.properties.HasFlag(GattCharacteristicProperties.Indicate);


    public Task Notify(byte[] data, params IPeripheral[] centrals)
        => this.Notify(data, CancellationToken.None, centrals);


    public async Task Notify(byte[] data, CancellationToken cancellationToken, params IPeripheral[] centrals)
    {
        if (this.native == null)
            throw new InvalidOperationException("Characteristic has not been built");

        using var writer = new DataWriter();
        writer.WriteBytes(data);
        var buffer = writer.DetachBuffer();

        if (centrals.Length == 0)
        {
            await this.native.NotifyValueAsync(buffer).AsTask(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            foreach (var central in centrals)
            {
                var client = this.native.SubscribedClients.FirstOrDefault(
                    c => c.Session.DeviceId.Id == central.Uuid
                );
                if (client != null)
                    await this.native.NotifyValueAsync(buffer, client).AsTask(cancellationToken).ConfigureAwait(false);
            }
        }
    }


    public void Dispose()
    {
        if (this.native != null)
        {
            if (this.onRead != null)
                this.native.ReadRequested -= this.OnReadRequested;
            if (this.onWrite != null)
                this.native.WriteRequested -= this.OnWriteRequested;
            if (this.CanNotify)
                this.native.SubscribedClientsChanged -= this.OnSubscribedClientsChanged;
        }
    }


    async void OnReadRequested(GattLocalCharacteristic sender, GattReadRequestedEventArgs args)
    {
        using var deferral = args.GetDeferral();
        try
        {
            var request = await args.GetRequestAsync();
            if (request == null)
                return;

            var peripheral = new Peripheral(args.Session);
            var readRequest = new ReadRequest(this, peripheral, (int)request.Offset);
            var result = await this.onRead!.Invoke(readRequest);

            if (result.Status == GattState.Success)
            {
                // a success with no data is an empty value - it used to go out as protocol error 0
                using var writer = new DataWriter();
                writer.WriteBytes(result.Data ?? []);
                request.RespondWithValue(writer.DetachBuffer());
            }
            else
            {
                request.RespondWithProtocolError(result.Status.ToAttErrorCode());
            }
        }
        catch
        {
            // async void - swallow to prevent crash
        }
    }


    async void OnWriteRequested(GattLocalCharacteristic sender, GattWriteRequestedEventArgs args)
    {
        using var deferral = args.GetDeferral();
        try
        {
            var request = await args.GetRequestAsync();
            if (request == null)
                return;

            var peripheral = new Peripheral(args.Session);

            using var reader = DataReader.FromBuffer(request.Value);
            var data = new byte[request.Value.Length];
            reader.ReadBytes(data);

            var isReplyNeeded = request.Option == GattWriteOption.WriteWithResponse;
            var responded = false;

            var writeRequest = new WriteRequest(
                this,
                peripheral,
                data,
                (int)request.Offset,
                isReplyNeeded,
                state =>
                {
                    responded = true;
                    if (isReplyNeeded)
                    {
                        if (state == GattState.Success)
                            request.Respond();
                        else
                            request.RespondWithProtocolError(state.ToAttErrorCode());
                    }
                }
            );

            await this.onWrite!.Invoke(writeRequest);

            if (!responded && isReplyNeeded)
                request.Respond();
        }
        catch
        {
            // async void - swallow to prevent crash
        }
    }


    async void OnSubscribedClientsChanged(GattLocalCharacteristic sender, object args)
    {
        try
        {
            var currentIds = new HashSet<string>();
            foreach (var client in sender.SubscribedClients)
            {
                var deviceId = client.Session.DeviceId.Id;
                currentIds.Add(deviceId);

                if (!this.subscribers.ContainsKey(deviceId))
                {
                    var peripheral = new Peripheral(client.Session);
                    this.subscribers[deviceId] = peripheral;

                    if (this.onSubscribe != null)
                        await this.onSubscribe.Invoke(new CharacteristicSubscription(this, peripheral, true));
                }
            }

            var removedIds = this.subscribers.Keys.Where(k => !currentIds.Contains(k)).ToList();
            foreach (var id in removedIds)
            {
                var peripheral = this.subscribers[id];
                this.subscribers.Remove(id);

                if (this.onSubscribe != null)
                    await this.onSubscribe.Invoke(new CharacteristicSubscription(this, peripheral, false));
            }
        }
        catch
        {
            // async void - swallow to prevent crash
        }
    }
}
