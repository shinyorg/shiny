using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;

namespace Shiny.BluetoothLE.Hosting;


public class GattService : IGattService, IGattServiceBuilder, IDisposable
{
    readonly List<GattCharacteristic> characteristics;
    GattServiceProvider? serviceProvider;


    public GattService(string uuid, bool primary)
    {
        this.Uuid = uuid;
        this.Primary = primary;
        this.characteristics = new List<GattCharacteristic>();
    }


    public string Uuid { get; }
    public bool Primary { get; }


    public IReadOnlyList<IGattCharacteristic> Characteristics =>
        this.characteristics.Cast<IGattCharacteristic>().ToList();


    public IGattCharacteristic AddCharacteristic(string uuid, Action<IGattCharacteristicBuilder> characteristicBuilder)
    {
        var ch = new GattCharacteristic(uuid);
        characteristicBuilder(ch);
        this.characteristics.Add(ch);
        return ch;
    }


    public async Task Build()
    {
        var result = await GattServiceProvider.CreateAsync(UuidHelper.ToUuid(this.Uuid));

        if (result.Error != BluetoothError.Success || result.ServiceProvider == null)
            throw new InvalidOperationException($"Failed to create GATT service '{this.Uuid}': {result.Error}");

        this.serviceProvider = result.ServiceProvider;

        foreach (var ch in this.characteristics)
            await ch.Build(this.serviceProvider);

        // a GattServiceProvider is not published until StartAdvertising is called - without it the service was
        // created but no central could see it. Connectable so centrals can reach it; not discoverable, so the service
        // UUID is not put in an advertisement - what is advertised stays up to StartAdvertising / AdvertiseBeacon
        this.serviceProvider.StartAdvertising(new GattServiceProviderAdvertisingParameters
        {
            IsConnectable = true,
            IsDiscoverable = false
        });
    }


    public void Dispose()
    {
        // unpublishes the service - it used to stay visible to centrals after RemoveService / ClearServices. Build
        // always starts publishing, and that completes asynchronously: the status can still read Created, so anything
        // but an already stopped (or aborted) provider is stopped - checking for Started left a just-added service up
        var status = this.serviceProvider?.AdvertisementStatus;
        if (this.serviceProvider != null && status is not (GattServiceProviderAdvertisementStatus.Stopped or GattServiceProviderAdvertisementStatus.Aborted))
        {
            try
            {
                this.serviceProvider.StopAdvertising();
            }
            catch
            {
                // nothing left to stop
            }
        }

        foreach (var ch in this.characteristics)
            ch.Dispose();
    }
}
