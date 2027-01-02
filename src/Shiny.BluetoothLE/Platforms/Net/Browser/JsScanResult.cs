using System.Text.Json.Serialization;

namespace Shiny.BluetoothLE;


/// <summary>
/// One manufacturer data entry from a Web Bluetooth advertisement.
/// </summary>
public class JsManufacturerData
{
    /// <summary>The Bluetooth SIG assigned company identifier.</summary>
    [JsonPropertyName("companyId")]
    public int CompanyId { get; set; }

    /// <summary>The payload, base64 encoded.</summary>
    [JsonPropertyName("data")]
    public string? Data { get; set; }
}


/// <summary>
/// One service data entry from a Web Bluetooth advertisement.
/// </summary>
public class JsAdvertisementServiceData
{
    /// <summary>The service UUID, in the 128-bit form Web Bluetooth reports.</summary>
    [JsonPropertyName("uuid")]
    public string? Uuid { get; set; }

    /// <summary>The payload, base64 encoded.</summary>
    [JsonPropertyName("data")]
    public string? Data { get; set; }
}


public class JsScanResult
{
    public string DeviceId { get; set; } = null!;
    public string? DeviceName { get; set; }

    [JsonPropertyName("rssi")]
    public int Rssi { get; set; }

    [JsonPropertyName("uuids")]
    public string[]? ServiceUuids { get; set; }

    [JsonPropertyName("txPower")]
    public int TxPower { get; set; }

    /// <summary>
    /// Whether the advertisement carried a TX power level at all - <see cref="TxPower"/> is 0 when it did not,
    /// and 0 dBm is also a real TX power.
    /// </summary>
    [JsonPropertyName("hasTxPower")]
    public bool HasTxPower { get; set; }

    /// <summary>
    /// Manufacturer data sections. Web Bluetooth reports these as a Map, flattened here.
    /// </summary>
    [JsonPropertyName("manufacturerData")]
    public JsManufacturerData[]? ManufacturerData { get; set; }

    /// <summary>
    /// Service data sections. Web Bluetooth reports these as a Map, flattened here.
    /// </summary>
    [JsonPropertyName("serviceData")]
    public JsAdvertisementServiceData[]? ServiceData { get; set; }
}


// What ble.js's scanSupport reports.
class JsScanSupport
{
    public bool Advertisements { get; set; }
    public bool Chooser { get; set; }
}


// A device this site was already granted, from ble.js's getDevices.
class JsDevice
{
    public string DeviceId { get; set; } = null!;
    public string? DeviceName { get; set; }
}


// Every Web Bluetooth payload is read through this rather than by JSInterop's reflection, so the browser backend works
// in an app with reflection-based System.Text.Json off (JsonSerializerIsReflectionEnabledByDefault=false) and in a
// trimmed one with it on. Reflection lost nested types in a trimmed publish: JsScanResult nests JsManufacturerData /
// JsAdvertisementServiceData and JsCharacteristic arrives as an array, and in both cases the trimmer kept the outer
// type but dropped the inner type's constructor (DeserializeNoConstructor). Results cross as JsonElement and are read
// here; arguments are strings, booleans, string[] and byte[] only.
// JSInterop's own options: camelCase names, read case-insensitively.
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(JsScanResult))]
[JsonSerializable(typeof(JsScanSupport))]
[JsonSerializable(typeof(JsDevice[]))]
[JsonSerializable(typeof(BrowserPeripheral.JsCharacteristic))]
[JsonSerializable(typeof(BrowserPeripheral.JsCharacteristic[]))]
[JsonSerializable(typeof(string[]))]
partial class BrowserBleJsonContext : JsonSerializerContext;
