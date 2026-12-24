using System;

namespace Shiny.BluetoothLE.Hosting.Infrastructure;


/// <summary>What a write to a Client Characteristic Configuration Descriptor asks for.</summary>
enum CccdSubscription
{
    Off,
    Notify,
    Indicate
}


/// <summary>
/// Decides how to answer a central's write to a CCCD (Bluetooth Core spec Vol 3 Part G 3.3.3.3).
/// </summary>
/// <remarks>
/// Android's hosting compared the value against the three well-known byte pairs and sent no response at all for
/// anything else, so the central waited out its 30 second ATT timeout and the link dropped. Compiled on every
/// target framework so it is unit tested on net11.0.
/// </remarks>
static class CccdWrite
{
    /// <summary>
    /// "Client Characteristic Configuration Descriptor Improperly Configured" - the common profile error code
    /// (Core Specification Supplement, Part B 1.2) for a CCCD value with bits the characteristic does not support.
    /// </summary>
    public const byte AttCccdImproperlyConfigured = 0xFD;
    public const byte AttInvalidOffset = 0x07;
    public const byte AttInvalidAttributeValueLength = 0x0D;


    /// <summary>
    /// Returns the ATT status to answer with, and on success the subscription the central asked for. Both bits set
    /// (0x0003) is valid when the characteristic supports both, and indications win - they are what the central
    /// will acknowledge. Reserved bits, or a bit for a property the characteristic lacks, are improperly configured.
    /// </summary>
    public static (byte AttStatus, CccdSubscription? Subscription) Evaluate(byte[] value, int offset, bool canNotify, bool canIndicate)
    {
        if (offset != 0)
            return (AttInvalidOffset, null);

        if (value.Length != 2)
            return (AttInvalidAttributeValueLength, null);

        var bits = value[0] | (value[1] << 8);
        var allowed = (canNotify ? 0x01 : 0) | (canIndicate ? 0x02 : 0);
        if ((bits & ~allowed) != 0)
            return (AttCccdImproperlyConfigured, null);

        var subscription = bits == 0
            ? CccdSubscription.Off
            : (bits & 0x02) != 0
                ? CccdSubscription.Indicate
                : CccdSubscription.Notify;

        return (GattStateExtensions.AttSuccess, subscription);
    }
}
