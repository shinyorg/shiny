using System;

namespace Shiny.BluetoothLE.Hosting.Infrastructure;


/// <summary>
/// Maps <see cref="GattState"/> onto ATT protocol error codes (Bluetooth Core spec, Vol 3 Part F, 3.4.1.1).
/// </summary>
/// <remarks>
/// Most <see cref="GattState"/> values already are ATT codes, but <see cref="GattState.InsufficientResources"/> (143)
/// and <see cref="GattState.Failure"/> (257) are Android status values: cast to a byte they became 0x8F and 0x01
/// (Invalid Handle), and parsed by name they threw on platforms without a member of that name.
/// </remarks>
static class GattStateExtensions
{
    public const byte AttSuccess = 0x00;
    public const byte AttUnlikelyError = 0x0E;
    public const byte AttInsufficientResources = 0x11;


    public static byte ToAttErrorCode(this GattState state) => state switch
    {
        GattState.Success => AttSuccess,
        GattState.ReadNotPermitted => 0x02,
        GattState.WriteNotPermitted => 0x03,
        GattState.InsufficientAuthentication => 0x05,
        GattState.RequestNotSupported => 0x06,
        GattState.InvalidOffset => 0x07,
        GattState.InvalidAttributeLength => 0x0D,
        GattState.InsufficientEncryption => 0x0F,
        GattState.InsufficientResources => AttInsufficientResources,
        _ => AttUnlikelyError
    };
}
