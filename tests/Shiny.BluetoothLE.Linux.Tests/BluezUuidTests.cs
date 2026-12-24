using Shiny.BluetoothLE.Bluez;

namespace Shiny.BluetoothLE.Linux.Tests;


public class BluezUuidTests
{
    [Theory]
    [InlineData("180D", "0000180d-0000-1000-8000-00805f9b34fb")]
    [InlineData("180d", "0000180d-0000-1000-8000-00805f9b34fb")]
    [InlineData("0x180D", "0000180d-0000-1000-8000-00805f9b34fb")]
    [InlineData("0000FEAA", "0000feaa-0000-1000-8000-00805f9b34fb")]
    [InlineData("12345678", "12345678-0000-1000-8000-00805f9b34fb")]
    [InlineData("0000180D-0000-1000-8000-00805F9B34FB", "0000180d-0000-1000-8000-00805f9b34fb")]
    [InlineData("{6E400001-B5A3-F393-E0A9-E50E24DCCA9E}", "6e400001-b5a3-f393-e0a9-e50e24dcca9e")]
    [InlineData(" 6e400001b5a3f393e0a9e50e24dcca9e ", "6e400001-b5a3-f393-e0a9-e50e24dcca9e")]
    public void Normalize_ExpandsToTheFull128BitForm(string input, string expected)
        => Assert.Equal(expected, BluezUuid.Normalize(input));


    [Theory]
    [InlineData("180D", "0000180d-0000-1000-8000-00805f9b34fb", true)]
    [InlineData("2a37", "00002A37-0000-1000-8000-00805F9B34FB", true)]
    [InlineData("180D", "0000180f-0000-1000-8000-00805f9b34fb", false)]
    [InlineData("180D", null, false)]
    public void AreEqual_IgnoresTheForm(string a, string? b, bool expected)
        => Assert.Equal(expected, BluezUuid.AreEqual(a, b));
}
