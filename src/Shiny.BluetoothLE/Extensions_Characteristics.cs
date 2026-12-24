using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Text;

namespace Shiny.BluetoothLE;


public static partial class Extensions
{
    /// <summary>
    /// Requests all services and characteristics from a peripheral.  Should only be used for niche cases or debugging.
    /// </summary>
    /// <param name="peripheral"></param>
    /// <returns></returns>
    public static IObservable<IReadOnlyList<BleCharacteristicInfo>> GetAllCharacteristics(this IPeripheral peripheral)
        => peripheral
            .GetServices()
            .SelectMany(x => x.Select(y => peripheral.GetCharacteristics(y.Uuid)))
            .Concat()
            .ToArray()
            .Select(results =>
            {
                var list = new List<BleCharacteristicInfo>();
                foreach (var result in results)
                    list.AddRange(result);

                return list;
            });


    /// <summary>
    /// Used for writing streams to a characteristic
    /// </summary>
    /// <param name="serviceUuid">The service of the characteristic</param>
    /// <param name="characteristicUuid">The characteristic to write to</param>
    /// <param name="stream">The stream to send</param>
    /// <param name="packetSendTimeout">How long to wait before timing out a packet send - defaults to 5 seconds</param>
    public static IObservable<BleWriteSegment> WriteCharacteristicBlob(this IPeripheral peripheral, string serviceUuid, string characteristicUuid, Stream stream, TimeSpan? packetSendTimeout = null) => Observable.Create<BleWriteSegment>(async (ob, ct) =>
    {
        var mtu = peripheral.Mtu;
        var buffer = new byte[mtu];
        var len = Convert.ToInt32(stream.Length);
        var pos = 0;
        var timeout = packetSendTimeout ?? TimeSpan.FromSeconds(5);

        var read = stream.Read(buffer, 0, buffer.Length);
        while (!ct.IsCancellationRequested && read > 0)
        {
            // Exactly the bytes this read produced, in a fresh array. Sending the whole buffer wrote whatever the
            // previous read left past `read` (a short read mid-stream, or the tail of the last chunk) to the
            // characteristic, and a shared buffer was overwritten under segments already handed to the observer.
            var chunk = buffer.AsSpan(0, read).ToArray();
            pos += read;

            await peripheral
                .WriteCharacteristic(serviceUuid, characteristicUuid, chunk)
                .Timeout(timeout)
                .ToTask(ct)
                .ConfigureAwait(false);

            ob.OnNext(new BleWriteSegment(chunk, pos, len));
            read = stream.Read(buffer, 0, buffer.Length);
        }
        ob.OnCompleted();

        return Disposable.Empty;
    });
    
    
    /// <summary>
    /// Checks if a characteristic can read
    /// </summary>
    /// <param name="ch"></param>
    /// <returns></returns>     
    public static bool CanRead(this BleCharacteristicInfo ch) => ch.Properties.HasFlag(CharacteristicProperties.Read);
    
    
    /// <summary>
    /// Checks if a characteristic can write with response
    /// </summary>
    /// <param name="ch"></param>
    /// <returns></returns> 
    public static bool CanWriteWithResponse(this BleCharacteristicInfo ch) => ch.Properties.HasFlag(CharacteristicProperties.Write);
    
    
    /// <summary>
    /// Checks if a characteristic can write without response
    /// </summary>
    /// <param name="ch"></param>
    /// <returns></returns> 
    public static bool CanWriteWithoutResponse(this BleCharacteristicInfo ch) => ch.Properties.HasFlag(CharacteristicProperties.WriteWithoutResponse);
    
    
    /// <summary>
    /// Checks if a characteristic has some form of write capabilities
    /// </summary>
    /// <param name="ch"></param>
    /// <returns></returns> 
    public static bool CanWrite(this BleCharacteristicInfo ch) =>
        ch.Properties.HasFlag(CharacteristicProperties.WriteWithoutResponse) ||
        ch.Properties.HasFlag(CharacteristicProperties.Write) ||
        ch.Properties.HasFlag(CharacteristicProperties.AuthenticatedSignedWrites);


    /// <summary>
    /// Checks if a characteristic has notification or indication capabilities
    /// </summary>
    /// <param name="ch"></param>
    /// <returns></returns>
    public static bool CanNotifyOrIndicate(this BleCharacteristicInfo ch) => ch.CanNotify() || ch.CanIndicate();


    /// <summary>
    /// Checks if a characteristic has notification capabilities
    /// </summary>
    /// <param name="ch"></param>
    /// <returns></returns>
    public static bool CanNotify(this BleCharacteristicInfo ch) =>
        ch.Properties.HasFlag(CharacteristicProperties.Notify) ||
        ch.Properties.HasFlag(CharacteristicProperties.NotifyEncryptionRequired) ||
        ch.CanIndicate();


    /// <summary>
    /// Checks if a characteristic has indication capabilities
    /// </summary>
    /// <param name="ch"></param>
    /// <returns></returns>
    public static bool CanIndicate(this BleCharacteristicInfo ch) =>
        ch.Properties.HasFlag(CharacteristicProperties.Indicate) ||
        ch.Properties.HasFlag(CharacteristicProperties.IndicateEncryptionRequired);


    /// <summary>
    /// Asserts that a characteristic has some form of write capabilities
    /// </summary>
    public static void AssertWrite(this BleCharacteristicInfo characteristic, bool withResponse)
    {
        if (!characteristic.CanWrite())
            throw new InvalidOperationException($"This characteristic '{characteristic.Uuid}' does not support writes");

        if (withResponse && !characteristic.CanWriteWithResponse())
            throw new InvalidOperationException($"This characteristic '{characteristic.Uuid}' does not support writes with response");
    }


    /// <summary>
    /// Asserts that a characteristic has read capabilities
    /// </summary>
    public static void AssertRead(this BleCharacteristicInfo characteristic)
    {
        if (!characteristic.CanRead())
            throw new InvalidOperationException($"This characteristic '{characteristic.Uuid}' does not support reads");
    }


    /// <summary>
    /// Asserts that a characteristic has notification capabilities
    /// </summary>
    /// <param name="characteristic"></param>
    /// <exception cref="InvalidOperationException"></exception>
    public static void AssertNotify(this BleCharacteristicInfo characteristic)
    {
        if (!characteristic.CanNotify())
            throw new InvalidOperationException($"This characteristic '{characteristic.Uuid}' does not support notifications");
    }


    /// <summary>
    /// Attempts to read device information a peripheral (if available)
    /// </summary>
    /// <param name="peripheral"></param>
    /// <returns></returns>
    public static IObservable<DeviceInfo> ReadDeviceInformation(this IPeripheral peripheral)
        => peripheral
            .GetCharacteristics(StandardUuids.DeviceInformationServiceUuid)
            .SelectMany(x => x.Select(y => peripheral.ReadCharacteristic(y.Service.Uuid, y.Uuid)))
            .Concat()
            .ToList()
            .Select(data =>
            {
                var dev = new DeviceInfo();
                foreach (var item in data)
                {
                    if (item.Data == null)
                        continue;

                    switch (item.Characteristic.Uuid.ToLower())
                    {
                        case "2a23":
                        case "00002a23-0000-1000-8000-00805f9b34fb":
                            dev = dev with { SystemId = Encoding.UTF8.GetString(item.Data) };
                            break;

                        case "2a24":
                        case "00002a24-0000-1000-8000-00805f9b34fb":
                            dev = dev with { ModelNumber = Encoding.UTF8.GetString(item.Data) };
                            break;

                        case "2a25":
                        case "00002a25-0000-1000-8000-00805f9b34fb":
                            dev = dev with { SerialNumber = Encoding.UTF8.GetString(item.Data) };
                            break;

                        case "2a26":
                        case "00002a26-0000-1000-8000-00805f9b34fb":
                            dev = dev with { FirmwareRevision = Encoding.UTF8.GetString(item.Data) };
                            break;

                        case "2a27":
                        case "00002a27-0000-1000-8000-00805f9b34fb":
                            dev = dev with { HardwareRevision = Encoding.UTF8.GetString(item.Data) };
                            break;

                        case "2a28":
                        case "00002a28-0000-1000-8000-00805f9b34fb":
                            dev = dev with { SoftwareRevision = Encoding.UTF8.GetString(item.Data) };
                            break;

                        case "2a29":
                        case "00002a29-0000-1000-8000-00805f9b34fb":
                            dev = dev with { ManufacturerName = Encoding.UTF8.GetString(item.Data) };
                            break;
                    }
                }
                return dev;
            });


    /// <summary>
    /// Reads battery information from a peripheral (if available)
    /// </summary>
    /// <param name="peripheral"></param>
    /// <returns></returns>
    public static IObservable<int> ReadBatteryInformation(this IPeripheral peripheral)
        => StandardIntObservable(peripheral, StandardUuids.BatteryService);

    /// <summary>
    /// Easy observable to connect to a standard BLE heart rate sensor (not guaranteed for all heart rate sensors)
    /// </summary>
    /// <param name="peripheral"></param>
    /// <returns></returns>
    /// <remarks>
    /// The Heart Rate Measurement characteristic (0x2A37) is notify-only, so this subscribes to its notifications
    /// for as long as the subscription lives - one value per measurement the sensor sends.
    /// </remarks>
    public static IObservable<int> HeartRateSensor(this IPeripheral peripheral) => peripheral
        .NotifyCharacteristic(StandardUuids.HeartRateMeasurementSensor.ServiceUuid, StandardUuids.HeartRateMeasurementSensor.CharacteristicUuid)
        .Select(x => ParseHeartRateMeasurement(x.Data))
        .Where(x => x != null)
        .Select(x => x!.Value);


    /// <summary>
    /// Reads the beats per minute from a Heart Rate Measurement (0x2A37) value: bit 0 of the flags byte says whether
    /// the value is a UINT8 or a little endian UINT16. Null when the value is too short to hold one.
    /// </summary>
    internal static int? ParseHeartRateMeasurement(byte[]? data)
    {
        if (data == null || data.Length < 2)
            return null;

        var isUInt16 = (data[0] & 0x01) != 0;
        if (!isUInt16)
            return data[1];

        if (data.Length < 3)
            return null;

        return data[1] | (data[2] << 8);
    }


    static IObservable<int> StandardIntObservable(IPeripheral peripheral, (string ServiceUuid, string CharacteristicUuid) uuid) => peripheral
        .ReadCharacteristic(uuid.ServiceUuid, uuid.CharacteristicUuid)
        .Where(x => x.Data != null && x.Data.Length > 0)
        .Select(x => (int)x.Data![0]);
}


public record BleWriteSegment(
    byte[] Chunk,
    int Position,
    int TotalLength
);


public record DeviceInfo
(
    string? SystemId = null,
    string? ManufacturerName = null,
    string? ModelNumber = null,
    string? SerialNumber = null,
    string? FirmwareRevision = null,
    string? HardwareRevision = null,
    string? SoftwareRevision = null
);