using System;

namespace Shiny.BluetoothLE.Hosting;


/// <summary>
/// Write modes supported by a hosted GATT characteristic. Combine them with <c>|</c>.
/// </summary>
/// <remarks>
/// <see cref="EncryptionRequired"/> is a modifier: on its own it means <see cref="Write"/> with encryption required.
/// </remarks>
[Flags]
public enum WriteOptions
{
    /// <summary>Accepts standard writes with response.</summary>
    Write = 1,

    /// <summary>Accepts unacknowledged writes without response.</summary>
    WriteWithoutResponse = 2,

    /// <summary>Accepts authenticated signed writes.</summary>
    AuthenticatedSignedWrites = 4,

    /// <summary>Requires the link to be encrypted before accepting writes.</summary>
    EncryptionRequired = 8
}
