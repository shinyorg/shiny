using System;
using System.Globalization;

namespace Shiny.BluetoothLE.Bluez;


/// <summary>
/// BlueZ reports every UUID in its full 128-bit lowercase form ("0000180d-0000-1000-8000-00805f9b34fb"), while apps
/// pass the short forms ("180D") the other platforms accept. Comparing the raw strings meant GetService("180D") and a
/// "180D" scan filter never matched anything on Linux.
/// </summary>
internal static class BluezUuid
{
    const string BaseSuffix = "-0000-1000-8000-00805f9b34fb";


    /// <summary>
    /// The full 128-bit lowercase form of a 16-bit, 32-bit or 128-bit UUID string (a <c>0x</c> prefix is allowed on
    /// the short forms). Anything that is not a UUID is returned trimmed and lowercased, so it still compares.
    /// </summary>
    public static string Normalize(string uuid)
    {
        ArgumentNullException.ThrowIfNull(uuid);
        var value = uuid.Trim();
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            value = value[2..];

        if (value.Length is 4 or 8 && UInt32.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var shortUuid))
            return shortUuid.ToString("x8", CultureInfo.InvariantCulture) + BaseSuffix;

        return Guid.TryParse(value, out var guid)
            ? guid.ToString("D")
            : value.ToLowerInvariant();
    }


    /// <summary>
    /// Whether two UUID strings name the same UUID, whatever form each is written in.
    /// </summary>
    public static bool AreEqual(string? a, string? b)
    {
        if (a == null || b == null)
            return a == b;

        return Normalize(a).Equals(Normalize(b), StringComparison.Ordinal);
    }
}
