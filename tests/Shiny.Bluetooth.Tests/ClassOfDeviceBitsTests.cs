using Shiny.Bluetooth.Infrastructure;
using Xunit;

namespace Shiny.Bluetooth.Tests;


public class ClassOfDeviceBitsTests
{
    [Theory]
    [InlineData(0x5A020Cu)] // smartphone: networking, capture, object transfer, telephony
    [InlineData(0x240404u)] // headset: rendering, audio
    [InlineData(0x00010Cu)] // laptop, no services
    [InlineData(0xFFE000u | 0x1FFCu)]
    public void Compose_RebuildsRawClass(uint raw)
    {
        // what Android hands out: getDeviceClass (major + minor) and hasService for each service bit
        var deviceClass = (int)(raw & 0x1FFC);
        var composed = ClassOfDeviceBits.Compose(deviceClass, mask => (raw & (uint)mask) != 0);

        Assert.Equal(raw & 0xFFFFFC, composed);
    }


    [Fact]
    public void Compose_KeepsServiceBits_MajorClassStillDecodes()
    {
        var device = new BluetoothDevice(new FakeOperations(), "AA:BB:CC:DD:EE:FF")
        {
            ClassOfDevice = ClassOfDeviceBits.Compose(0x020C, mask => mask == 0x400000) // phone + telephony
        };

        Assert.Equal(0x40020Cu, device.ClassOfDevice);
        Assert.Equal(BluetoothMajorDeviceClass.Phone, device.MajorDeviceClass);
    }
}
