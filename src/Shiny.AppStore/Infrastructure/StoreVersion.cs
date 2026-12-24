namespace Shiny.AppStore.Infrastructure;


static class StoreVersion
{
    /// <summary>
    /// Parses a store version the way <see cref="IPlatform.AppVersion"/> reads the running app's: a single-part version
    /// ("2") is padded to "2.0", which <see cref="Version.TryParse(string?, out Version?)"/> would otherwise reject.
    /// </summary>
    public static bool TryParse(string? value, out Version version)
    {
        version = new Version(0, 0);
        var trimmed = value?.Trim();
        if (String.IsNullOrEmpty(trimmed))
            return false;

        if (!trimmed.Contains('.'))
            trimmed += ".0";

        if (!Version.TryParse(trimmed, out var parsed))
            return false;

        version = parsed;
        return true;
    }


    /// <summary>
    /// Parses a Microsoft Store DisplayCatalog package version: an MSIX version packed into a UInt64 string
    /// (major, minor, build and revision 16 bits each, e.g. "281565382770688" is 1.21.3231.0). A dotted version is
    /// accepted as well.
    /// </summary>
    public static bool TryParseMsix(string? value, out Version version)
    {
        var trimmed = value?.Trim();
        if (UInt64.TryParse(trimmed, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var packed))
        {
            version = new Version(
                (int)(packed >> 48),
                (int)((packed >> 32) & 0xFFFF),
                (int)((packed >> 16) & 0xFFFF),
                (int)(packed & 0xFFFF)
            );
            return true;
        }
        return TryParse(trimmed, out version);
    }
}
