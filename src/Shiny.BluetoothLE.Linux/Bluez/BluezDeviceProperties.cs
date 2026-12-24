using System;
using System.Collections.Generic;
using System.Linq;
using Tmds.DBus.Protocol;

namespace Shiny.BluetoothLE.Bluez;


/// <summary>
/// The org.bluez.Device1 properties a scan cares about, read from an <c>a{sv}</c> property dictionary - the body of
/// InterfacesAdded / GetManagedObjects, or the changed half of PropertiesChanged. A property that was not in the
/// dictionary stays null, so a PropertiesChanged (which only carries what changed) can be merged over what is
/// already known about the device.
/// </summary>
internal sealed class BluezDeviceProperties
{
    public string? Name { get; set; }
    public string? Address { get; set; }
    public short? Rssi { get; set; }
    public short? TxPower { get; set; }
    public string[]? Uuids { get; set; }
    public bool? Connected { get; set; }
    public Dictionary<ushort, byte[]>? ManufacturerData { get; set; }
    public Dictionary<string, byte[]>? ServiceData { get; set; }


    /// <summary>
    /// Reads an <c>a{sv}</c> property dictionary. The reader is taken by <c>ref</c> (it is a ref struct - see
    /// <see cref="DbusExtensions.SkipVariant"/>) and is left after the dictionary.
    /// </summary>
    public static BluezDeviceProperties Read(ref Reader reader)
    {
        var props = new BluezDeviceProperties();
        var propsEnd = reader.ReadArrayStart(DBusType.DictEntry);
        while (reader.HasNext(propsEnd))
        {
            var propName = reader.ReadString();
            switch (propName)
            {
                case "Name":
                    props.Name = reader.ReadStringVariant();
                    break;

                case "Address":
                    props.Address = reader.ReadStringVariant();
                    break;

                case "RSSI":
                    props.Rssi = reader.ReadInt16Variant();
                    break;

                case "TxPower":
                    props.TxPower = reader.ReadInt16Variant();
                    break;

                case "UUIDs":
                    props.Uuids = reader.ReadStringArrayVariant();
                    break;

                case "Connected":
                    props.Connected = reader.ReadBoolVariant();
                    break;

                // a{qv} and a{sv} with ay values - read as a whole variant (which reads its own signature, like
                // SkipVariant) and converted, rather than walked by hand
                case "ManufacturerData":
                    props.ManufacturerData = ToManufacturerData(reader.ReadVariantValue());
                    break;

                case "ServiceData":
                    props.ServiceData = ToServiceData(reader.ReadVariantValue());
                    break;

                default:
                    reader.SkipVariant();
                    break;
            }
        }
        return props;
    }


    /// <summary>
    /// BlueZ ManufacturerData: <c>a{qv}</c>, company identifier to a byte array.
    /// </summary>
    public static Dictionary<ushort, byte[]> ToManufacturerData(VariantValue value)
    {
        var result = new Dictionary<ushort, byte[]>();
        value = Unwrap(value);
        if (value.Type != VariantValueType.Dictionary)
            return result;

        for (var i = 0; i < value.Count; i++)
        {
            var entry = value.GetDictionaryEntry(i);
            var key = Unwrap(entry.Key);
            var data = ToBytes(entry.Value);
            if (key.Type == VariantValueType.UInt16 && data != null)
                result[key.GetUInt16()] = data;
        }
        return result;
    }


    /// <summary>
    /// BlueZ ServiceData: <c>a{sv}</c>, the full 128-bit service UUID to a byte array.
    /// </summary>
    public static Dictionary<string, byte[]> ToServiceData(VariantValue value)
    {
        var result = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        value = Unwrap(value);
        if (value.Type != VariantValueType.Dictionary)
            return result;

        for (var i = 0; i < value.Count; i++)
        {
            var entry = value.GetDictionaryEntry(i);
            var key = Unwrap(entry.Key);
            var data = ToBytes(entry.Value);
            if (key.Type == VariantValueType.String && data != null)
                result[key.GetString()] = data;
        }
        return result;
    }


    /// <summary>
    /// Lays <paramref name="changed"/> over this, keeping what it does not mention. The advertisement payloads are
    /// replaced whole - BlueZ always sends the complete dictionary.
    /// </summary>
    public void Merge(BluezDeviceProperties changed)
    {
        this.Name = changed.Name ?? this.Name;
        this.Address = changed.Address ?? this.Address;
        this.Rssi = changed.Rssi ?? this.Rssi;
        this.TxPower = changed.TxPower ?? this.TxPower;
        this.Uuids = changed.Uuids ?? this.Uuids;
        this.Connected = changed.Connected ?? this.Connected;
        this.ManufacturerData = changed.ManufacturerData ?? this.ManufacturerData;
        this.ServiceData = changed.ServiceData ?? this.ServiceData;
    }


    /// <summary>
    /// Whether a scan filtered on <paramref name="serviceUuids"/> should report this device: no filter passes
    /// everything, otherwise one of the device's advertised service UUIDs (or a service data UUID) has to match,
    /// whatever form either side is written in.
    /// </summary>
    public bool MatchesServiceFilter(string[]? serviceUuids)
    {
        if (serviceUuids == null || serviceUuids.Length == 0)
            return true;

        var advertised = (this.Uuids ?? [])
            .Concat(this.ServiceData?.Keys ?? Enumerable.Empty<string>())
            .Select(BluezUuid.Normalize)
            .ToHashSet(StringComparer.Ordinal);

        return serviceUuids.Any(x => advertised.Contains(BluezUuid.Normalize(x)));
    }


    public AdvertisementData ToAdvertisementData() => AdvertisementData.FromDeviceProperties(
        this.Name,
        this.Uuids,
        this.TxPower,
        this.ManufacturerData,
        this.ServiceData
    );


    static VariantValue Unwrap(VariantValue value)
    {
        while (value.Type == VariantValueType.Variant)
            value = value.GetVariantValue();

        return value;
    }


    static byte[]? ToBytes(VariantValue value)
    {
        value = Unwrap(value);
        if (value.Type != VariantValueType.Array || value.ItemType != VariantValueType.Byte)
            return null;

        return value.GetArray<byte>();
    }
}
