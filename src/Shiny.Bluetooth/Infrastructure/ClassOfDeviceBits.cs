namespace Shiny.Bluetooth.Infrastructure;


/// <summary>
/// Rebuilds a raw 24-bit Class of Device from platforms that only hand it out in pieces.
/// </summary>
/// <remarks>
/// Android's BluetoothClass exposes the major and minor device class (bits 2-12) through getDeviceClass and the
/// major service classes (bits 13-23) only one at a time through hasService. Reading getDeviceClass alone dropped
/// every service bit. Compiled on every target framework so it is unit tested on net11.0.
/// </remarks>
static class ClassOfDeviceBits
{
    public const int FirstServiceBit = 13;
    public const int LastServiceBit = 23;
    public const uint DeviceClassMask = 0x1FFC;


    /// <param name="deviceClass">The major and minor device class bits (Android BluetoothClass.getDeviceClass).</param>
    /// <param name="hasService">Whether one major service class bit (passed as its mask) is set (BluetoothClass.hasService).</param>
    public static uint Compose(int deviceClass, Func<int, bool> hasService)
    {
        var cod = (uint)deviceClass & DeviceClassMask;
        var serviceBits = Enumerable
            .Range(FirstServiceBit, LastServiceBit - FirstServiceBit + 1)
            .Select(bit => 1 << bit)
            .Where(hasService);

        foreach (var mask in serviceBits)
            cod |= (uint)mask;

        return cod;
    }
}
