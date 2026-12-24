using System;
using System.Globalization;

namespace Shiny.BluetoothLE;


/// <summary>
/// The C# side of ble.js's <c>toUuid</c>: Web Bluetooth reports every UUID in its full 128-bit lowercase form, while
/// apps pass the short forms ("180D") the other platforms accept, so comparisons go through the full form.
/// </summary>
static class BrowserUuid
{
    const string BaseSuffix = "-0000-1000-8000-00805f9b34fb";


    /// <summary>The full 128-bit lowercase form of a 16-bit, 32-bit or 128-bit UUID string.</summary>
    public static string Normalize(string uuid)
    {
        ArgumentNullException.ThrowIfNull(uuid);
        var value = uuid.Trim();
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            value = value[2..];

        if (value.Length is 4 or 8 && UInt32.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var shortUuid))
            return shortUuid.ToString("x8", CultureInfo.InvariantCulture) + BaseSuffix;

        return value.ToLowerInvariant();
    }


    /// <summary>Whether two UUID strings name the same UUID, whatever form each is written in.</summary>
    public static bool AreEqual(string a, string b)
        => Normalize(a).Equals(Normalize(b), StringComparison.Ordinal);
}
