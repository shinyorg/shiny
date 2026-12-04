using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Shiny.Net.Discovery;

namespace Shiny.AirPlay.Protocol;


/// <summary>
/// Merges <c>_raop._tcp</c> ("AABBCCDDEEFF@Name") and <c>_airplay._tcp</c> ("Name", TXT deviceid=...)
/// advertisements into one <see cref="AirPlayDevice"/> per device id and decides how to talk to it.
/// </summary>
internal sealed class AirPlayDeviceParser
{
    public const string RaopService = "_raop._tcp";
    public const string AirPlayService = "_airplay._tcp";

    // AirPlay "flags" / RAOP "sf" bits
    const ulong FlagPinRequired = 1 << 3;
    const ulong FlagPasswordRequired = 1 << 7;

    const AirPlayFeatures HomeKitPairing =
        AirPlayFeatures.SupportsHKPairingAndAccessControl |
        AirPlayFeatures.SupportsCoreUtilsPairingAndEncryption |
        AirPlayFeatures.SupportsSystemPairing;

    readonly Dictionary<string, Entry> entries = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, string> instanceToId = new(StringComparer.OrdinalIgnoreCase);


    sealed class Entry
    {
        public MdnsService? Raop;
        public MdnsService? AirPlay;
        public AirPlayDevice? Last;
    }


    public AirPlayDeviceChange? Apply(MdnsBrowseResult result)
    {
        var service = result.Service;
        var isRaop = service.ServiceType.TrimEnd('.').StartsWith(RaopService, StringComparison.OrdinalIgnoreCase);
        var key = $"{(isRaop ? RaopService : AirPlayService)}/{service.InstanceName}";
        var id = DeviceIdOf(service, isRaop) ?? (this.instanceToId.TryGetValue(key, out var known) ? known : null);
        if (id == null)
            return null;

        this.instanceToId[key] = id;
        if (!this.entries.TryGetValue(id, out var entry))
        {
            entry = new Entry();
            this.entries[id] = entry;
        }

        var found = result.Status == MdnsBrowseStatus.Found;
        if (isRaop)
            entry.Raop = found ? service : null;
        else
            entry.AirPlay = found ? service : null;

        if (entry.Raop == null && entry.AirPlay == null)
        {
            this.entries.Remove(id);
            return entry.Last == null ? null : new AirPlayDeviceChange(entry.Last, AirPlayDeviceChangeType.Disappeared);
        }

        var device = Build(id, entry.Raop, entry.AirPlay);
        var type = entry.Last == null ? AirPlayDeviceChangeType.Appeared : AirPlayDeviceChangeType.Updated;
        if (entry.Last != null && SameDevice(entry.Last, device))
            return null;

        entry.Last = device;
        return new AirPlayDeviceChange(device, type);
    }


    internal static AirPlayDevice Build(string id, MdnsService? raop, MdnsService? airplay)
    {
        var raopTxt = raop?.TxtRecords ?? new Dictionary<string, string>();
        var airplayTxt = airplay?.TxtRecords ?? new Dictionary<string, string>();

        var features = ParseFeatures(Get(airplayTxt, "features") ?? Get(raopTxt, "ft"));
        var flags = ParseHex(Get(airplayTxt, "flags") ?? Get(raopTxt, "sf"));
        var hasPk = Get(airplayTxt, "pk") != null || Get(raopTxt, "pk") != null;
        var homeKit = (features & HomeKitPairing) != 0 || hasPk;
        var airPlay2 = homeKit && features.HasFlag(AirPlayFeatures.SupportsUnifiedMediaControl);

        var et = (Get(raopTxt, "et") ?? "").Split(',').Select(x => x.Trim()).ToArray();
        var raopUsable = raop != null && (et.Contains("0") || et.Contains("1") || et.Length == 1 && et[0].Length == 0);
        var audio = raop != null || features.HasFlag(AirPlayFeatures.Audio);

        var name = airplay?.InstanceName ?? NameFromRaop(raop!.InstanceName);
        var addresses = (airplay?.Addresses ?? Array.Empty<IPAddress>())
            .Concat(raop?.Addresses ?? Array.Empty<IPAddress>())
            .Distinct()
            .OrderBy(x => x.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
            .ToArray();

        var pairing = !airPlay2
            ? AirPlayPairingRequirement.None
            : (flags & FlagPinRequired) != 0 ? AirPlayPairingRequirement.Pin : AirPlayPairingRequirement.Transient;

        var txt = new Dictionary<string, IReadOnlyDictionary<string, string>>();
        if (raop != null)
            txt[RaopService] = raopTxt;
        if (airplay != null)
            txt[AirPlayService] = airplayTxt;

        return new AirPlayDevice
        {
            Id = id,
            Name = name,
            Model = Get(airplayTxt, "model") ?? Get(raopTxt, "am"),
            HostName = airplay?.HostName ?? raop?.HostName,
            Addresses = addresses,
            RaopPort = raop?.Port ?? 0,
            AirPlayPort = airplay?.Port ?? 0,
            Features = features,
            RequiresPassword = IsTrue(Get(raopTxt, "pw")) || IsTrue(Get(airplayTxt, "pw")) || (flags & FlagPasswordRequired) != 0,
            Pairing = pairing,
            SupportsAudio = audio && (airPlay2 || raopUsable),
            TxtRecords = txt
        };
    }


    /// <summary>The protocol <see cref="IAirPlaySender.Connect"/> uses unless the caller forces one.</summary>
    internal static AirPlayProtocol PreferredProtocol(AirPlayDevice device)
        => device.Pairing != AirPlayPairingRequirement.None ? AirPlayProtocol.AirPlay2 : AirPlayProtocol.Raop;


    static string? DeviceIdOf(MdnsService service, bool isRaop)
    {
        if (isRaop)
        {
            var at = service.InstanceName.IndexOf('@');
            var hex = at > 0 ? service.InstanceName[..at] : null;
            return hex != null && hex.Length == 12 && hex.All(Uri.IsHexDigit) ? FormatMac(hex) : null;
        }

        var id = Get(service.TxtRecords, "deviceid");
        return id?.ToUpperInvariant();
    }


    static string FormatMac(string hex)
        => string.Join(':', Enumerable.Range(0, 6).Select(i => hex.Substring(i * 2, 2))).ToUpperInvariant();


    static string NameFromRaop(string instance)
    {
        var at = instance.IndexOf('@');
        return at >= 0 ? instance[(at + 1)..] : instance;
    }


    internal static AirPlayFeatures ParseFeatures(string? value)
    {
        if (value == null)
            return AirPlayFeatures.None;

        var parts = value.Split(',');
        var low = ParseHex(parts[0]);
        var high = parts.Length > 1 ? ParseHex(parts[1]) : 0;
        return (AirPlayFeatures)((high << 32) | (low & 0xFFFFFFFF));
    }


    static ulong ParseHex(string? value)
    {
        if (value == null)
            return 0;

        var v = value.Trim();
        if (v.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            v = v[2..];

        return ulong.TryParse(v, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var result) ? result : 0;
    }


    static string? Get(IReadOnlyDictionary<string, string> txt, string key)
        => txt.TryGetValue(key, out var v) ? v : txt.FirstOrDefault(x => x.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Value;


    static bool IsTrue(string? value) => value != null && (value.Equals("true", StringComparison.OrdinalIgnoreCase) || value == "1");


    static bool SameDevice(AirPlayDevice a, AirPlayDevice b)
        => a.Name == b.Name &&
           a.RaopPort == b.RaopPort &&
           a.AirPlayPort == b.AirPlayPort &&
           a.Features == b.Features &&
           a.Pairing == b.Pairing &&
           a.RequiresPassword == b.RequiresPassword &&
           a.Addresses.SequenceEqual(b.Addresses);
}
