using System.Buffers;
using System.Reflection;
using Shiny.BluetoothLE.Bluez;
using Tmds.DBus.Protocol;

namespace Shiny.BluetoothLE.Linux.Tests;


public class BluezDevicePropertiesTests
{
    const string Eddystone = "0000feaa-0000-1000-8000-00805f9b34fb";
    static readonly byte[] IBeacon = [0x02, 0x15, 0xE2, 0xC5, 0x6D, 0xB5];


    [Fact]
    public void Read_ParsesManufacturerAndServiceData_FromTheWireFormat()
    {
        // what BlueZ sends in InterfacesAdded / PropertiesChanged for an iBeacon + Eddystone advertiser -
        // manufacturer and service data were skipped before, so every Linux beacon feature saw nothing
        var message = WireMessage.PropertiesChanged((ref MessageWriter writer) =>
        {
            var dict = writer.WriteDictionaryStart();
            writer.WriteDictionaryEntryStart();
            writer.WriteString("Address");
            writer.WriteVariantString("AA:BB:CC:DD:EE:FF");

            writer.WriteDictionaryEntryStart();
            writer.WriteString("Name");
            writer.WriteVariantString("Beacon");

            writer.WriteDictionaryEntryStart();
            writer.WriteString("RSSI");
            writer.WriteVariantInt16(-61);

            writer.WriteDictionaryEntryStart();
            writer.WriteString("ManufacturerData");
            writer.WriteVariant(new Dict<ushort, VariantValue>(new Dictionary<ushort, VariantValue>
            {
                [0x004C] = VariantValue.Array(IBeacon)
            }).AsVariantValue());

            // an unhandled property between the two, so a reader that loses its place shows up
            writer.WriteDictionaryEntryStart();
            writer.WriteString("Paired");
            writer.WriteVariantBool(false);

            writer.WriteDictionaryEntryStart();
            writer.WriteString("ServiceData");
            writer.WriteVariant(new Dict<string, VariantValue>(new Dictionary<string, VariantValue>
            {
                [Eddystone] = VariantValue.Array(new byte[] { 0x10, 0xEE })
            }).AsVariantValue());

            writer.WriteDictionaryEntryStart();
            writer.WriteString("UUIDs");
            writer.WriteVariant(VariantValue.Array(new[] { Eddystone }));

            writer.WriteDictionaryEntryStart();
            writer.WriteString("Connected");
            writer.WriteVariantBool(true);
            writer.WriteDictionaryEnd(dict);
        });

        var reader = message.GetBodyReader();
        Assert.Equal(BluezConstants.DeviceInterface, reader.ReadString());
        var props = BluezDeviceProperties.Read(ref reader);

        Assert.Equal("AA:BB:CC:DD:EE:FF", props.Address);
        Assert.Equal("Beacon", props.Name);
        Assert.Equal((short)-61, props.Rssi);
        Assert.True(props.Connected);
        Assert.Equal([Eddystone], props.Uuids!);
        Assert.Equal(IBeacon, props.ManufacturerData![0x004C]);
        Assert.Equal(new byte[] { 0x10, 0xEE }, props.ServiceData![Eddystone]);

        // and the reader is left after the dictionary - the invalidated-properties array follows
        Assert.Empty(reader.ReadArrayOfString());

        var ad = props.ToAdvertisementData();
        Assert.Equal((ushort)0x004C, ad.ManufacturerData!.CompanyId);
        Assert.Equal(IBeacon, ad.ManufacturerData.Data);
        Assert.Equal(Eddystone, Assert.Single(ad.ServiceData!).Uuid);
        Assert.Null(ad.TxPower);
    }


    [Fact]
    public void ToManufacturerData_FromAVariantValue()
    {
        var value = new Dict<ushort, VariantValue>(new Dictionary<ushort, VariantValue>
        {
            [0x0059] = VariantValue.Array(new byte[] { 1, 2, 3 })
        }).AsVariantValue();

        var result = BluezDeviceProperties.ToManufacturerData(value);
        Assert.Equal(new byte[] { 1, 2, 3 }, result[0x0059]);
    }


    [Fact]
    public void ToManufacturerData_NotADictionary_IsEmpty()
        => Assert.Empty(BluezDeviceProperties.ToManufacturerData(VariantValue.String("nope")));


    [Fact]
    public void TxPower_ZeroIsReported_AbsentIsNull()
    {
        Assert.Equal(0, new BluezDeviceProperties { TxPower = 0 }.ToAdvertisementData().TxPower);
        Assert.Null(new BluezDeviceProperties().ToAdvertisementData().TxPower);
    }


    [Fact]
    public void Merge_KeepsWhatTheChangeDoesNotCarry()
    {
        // an RSSI-only PropertiesChanged must not wipe the manufacturer data the scan already has
        var known = new BluezDeviceProperties
        {
            Name = "Beacon",
            Rssi = -70,
            ManufacturerData = new() { [0x004C] = IBeacon }
        };
        known.Merge(new BluezDeviceProperties { Rssi = -55 });

        Assert.Equal((short)-55, known.Rssi);
        Assert.Equal("Beacon", known.Name);
        Assert.Equal(IBeacon, known.ManufacturerData[0x004C]);
    }


    [Theory]
    [InlineData(null, true)]
    [InlineData(new string[0], true)]
    [InlineData(new[] { "180D" }, true)]
    [InlineData(new[] { "0000180D-0000-1000-8000-00805F9B34FB" }, true)]
    [InlineData(new[] { "FEAA" }, true)]       // a service data UUID counts too
    [InlineData(new[] { "180F" }, false)]
    public void MatchesServiceFilter_ComparesExpandedUuids(string[]? filter, bool expected)
    {
        var props = new BluezDeviceProperties
        {
            Uuids = ["0000180d-0000-1000-8000-00805f9b34fb"],
            ServiceData = new() { [Eddystone] = [1] }
        };
        Assert.Equal(expected, props.MatchesServiceFilter(filter));
    }


    [Fact]
    public void MatchesServiceFilter_NothingAdvertised_FailsAFilter()
        => Assert.False(new BluezDeviceProperties().MatchesServiceFilter(["180D"]));
}


/// <summary>
/// Builds a real D-Bus message with Tmds' own writer and reads it back with its own parser, so the reader code
/// runs against the exact wire format BlueZ produces. Tmds only parses messages off a socket, so its internal
/// parser is reached through reflection - pinned to the central Tmds.DBus.Protocol version; if an upgrade moves
/// it, this helper is what breaks, not the code under test.
/// </summary>
static class WireMessage
{
    // by ref: MessageWriter is a struct, and one passed by value writes into a copy the message never sees
    public delegate void WriteBody(ref MessageWriter writer);


    public static Message PropertiesChanged(WriteBody writeChangedProperties)
    {
        using var connection = new DBusConnection("unix:path=/nonexistent");
        var writer = connection.GetMessageWriter();
        writer.WriteSignalHeader(
            null,
            "/org/bluez/hci0/dev_AA_BB_CC_DD_EE_FF",
            BluezConstants.PropertiesInterface,
            "PropertiesChanged",
            "sa{sv}as"
        );
        writer.WriteString(BluezConstants.DeviceInterface);
        writeChangedProperties(ref writer);
        writer.WriteArray(Array.Empty<string>());
        var buffer = writer.CreateMessage();

        var pooled = (ReadOnlySequence<byte>)typeof(MessageBuffer)
            .GetMethod("AsReadOnlySequence", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(buffer, null)!;

        // copied out of the writer's pooled memory, which the parsed message would otherwise point into
        var sequence = new ReadOnlySequence<byte>(pooled.ToArray());

        var poolType = typeof(Message).Assembly.GetType("Tmds.DBus.Protocol.MessagePool")!;
        var pool = Activator.CreateInstance(poolType, nonPublic: true);
        var args = new object?[] { pool, sequence, null, false };
        var message = typeof(Message)
            .GetMethod("TryReadMessage", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, args);

        return (Message)(message ?? throw new InvalidOperationException("Tmds could not parse the message"));
    }
}
