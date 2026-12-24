using System.Net;
using System.Text;
using Tmds.DBus.Protocol;
using MessageNotification = Tmds.DBus.Protocol.Notification<Tmds.DBus.Protocol.Message>;

namespace Shiny.Net.Wifi.NetworkManager;


/// <summary>An access point as NetworkManager describes it.</summary>
internal sealed record NmAccessPoint(
    string Path,
    string Ssid,
    string? Bssid,
    byte Strength,
    uint FrequencyMhz,
    WifiSecurity Security
);


/// <summary>The addressing NetworkManager assigned to a device.</summary>
internal sealed record NmIpConfig(
    IReadOnlyList<IPAddress> Addresses,
    IReadOnlyList<IPAddress> Nameservers,
    IPAddress? Gateway,
    int PrefixLength
);


/// <summary>
/// The subscriptions <see cref="LinuxWifiManager"/> listens with, and the connection they live on.
/// </summary>
/// <remarks>
/// A match rule dies with its connection, so <see cref="Lost"/> - the <c>DisconnectedAsync</c> of the
/// exact connection the watches were added on - tells the owner when to subscribe again.
/// </remarks>
internal sealed class NmWatch(IDisposable[] subscriptions, Task<Exception?> lost) : IDisposable
{
    /// <summary>Completes with the reason (null when there is none) once the connection drops.</summary>
    public Task<Exception?> Lost => lost;

    public void Dispose()
    {
        foreach (var subscription in subscriptions)
        {
            try
            {
                subscription.Dispose();
            }
            catch
            {
                // a handle on a dead connection has nothing left to release
            }
        }
    }
}


/// <summary>Where <see cref="LinuxWifiManager"/> gets its watch from - a seam so re-subscribing can be tested without a bus.</summary>
internal interface INmWifiWatchSource
{
    /// <summary>
    /// Watches NetworkManager for anything that may have moved the current network, including
    /// NetworkManager itself restarting (which also renumbers its objects).
    /// </summary>
    Task<NmWatch> Watch(Action onChanged, CancellationToken ct = default);

    /// <summary>Drops cached object paths, so the next read finds them again.</summary>
    void ForgetDevice();
}


/// <summary>
/// A thin client over the NetworkManager D-Bus API on the system bus.
/// </summary>
/// <remarks>
/// Only the Wi-Fi corner of NetworkManager is covered: the manager object, the first wireless
/// device, its access points, its IPv4 configuration and the activate/deactivate calls.
/// </remarks>
internal sealed class NmClient : INmWifiWatchSource, IAsyncDisposable
{
    /// <summary>NM_MANAGER_ERROR_CONNECTION_NOT_ACTIVE - deactivating something that already went down.</summary>
    public const string ConnectionNotActiveError = "org.freedesktop.NetworkManager.ConnectionNotActive";

    readonly SemaphoreSlim connectLock = new(1, 1);
    DBusConnection? connection;
    volatile string? wifiDevicePath;


    public async Task<DBusConnection> GetConnection(CancellationToken ct = default)
    {
        var existing = this.connection;
        if (existing != null)
            return existing;

        // two callers racing here would each connect, and the loser's connection would leak
        await this.connectLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (this.connection == null)
            {
                var address = DBusAddress.System
                    ?? throw new WifiException("No D-Bus system bus address is set - DBUS_SYSTEM_BUS_ADDRESS is empty and the default socket is missing");

                var created = new DBusConnection(address);
                try
                {
                    await created.ConnectAsync().ConfigureAwait(false);
                }
                catch
                {
                    created.Dispose();
                    throw;
                }
                this.connection = created;
                _ = this.ForgetWhenDisconnected(created);
            }
            return this.connection;
        }
        finally
        {
            this.connectLock.Release();
        }
    }


    /// <summary>
    /// A dead connection fails every call made on it, so once the bus drops it is forgotten (with the
    /// device path, which may not survive whatever took the bus down) and the next call connects again.
    /// </summary>
    async Task ForgetWhenDisconnected(DBusConnection conn)
    {
        try
        {
            await conn.DisconnectedAsync().ConfigureAwait(false);
        }
        catch
        {
            // the reason does not matter here - only that it is gone
        }

        if (Interlocked.CompareExchange(ref this.connection, null, conn) == conn)
            this.ForgetDevice();
    }


    /// <inheritdoc />
    public void ForgetDevice() => this.wifiDevicePath = null;


    /// <summary>
    /// The object path of the first Wi-Fi device NetworkManager knows about.
    /// </summary>
    /// <remarks>
    /// Cached, because it does not change while NetworkManager runs unless a USB adapter is
    /// hot-plugged - and a machine with two Wi-Fi radios is rare enough that picking the first is
    /// the right default rather than a guess worth surfacing. A NetworkManager restart renumbers the
    /// devices, so <see cref="ForgetDevice"/> drops it when that happens or a read fails.
    /// </remarks>
    public async Task<string> GetWifiDevicePath(CancellationToken ct = default)
    {
        var cached = this.wifiDevicePath;
        if (cached != null)
            return cached;

        var conn = await this.GetConnection(ct).ConfigureAwait(false);
        var devices = await conn
            .GetObjectPathArrayProperty(NmConstants.RootPath, NmConstants.ManagerInterface, "Devices")
            .ConfigureAwait(false);

        foreach (var path in devices)
        {
            var type = await conn
                .GetUInt32Property(path, NmConstants.DeviceInterface, "DeviceType")
                .ConfigureAwait(false);

            if (type == NmConstants.DeviceTypeWifi)
            {
                this.wifiDevicePath = path;
                return path;
            }
        }
        throw new WifiException("NetworkManager reports no Wi-Fi device on this machine");
    }


    public async Task<string> GetInterfaceName(string devicePath, CancellationToken ct = default)
    {
        var conn = await this.GetConnection(ct).ConfigureAwait(false);
        return await conn
            .GetStringProperty(devicePath, NmConstants.DeviceInterface, "Interface")
            .ConfigureAwait(false);
    }


    public async Task RequestScan(string devicePath, CancellationToken ct = default)
    {
        var conn = await this.GetConnection(ct).ConfigureAwait(false);
        var writer = conn.GetMessageWriter();
        writer.WriteMethodCallHeader(
            destination: NmConstants.Service,
            path: devicePath,
            @interface: NmConstants.WirelessInterface,
            member: "RequestScan",
            signature: "a{sv}"
        );
        writer.WriteDictionary(new Dictionary<string, VariantValue>());

        await conn.CallMethodAsync(writer.CreateMessage()).ConfigureAwait(false);
    }


    public async Task<IReadOnlyList<NmAccessPoint>> GetAccessPoints(string devicePath, CancellationToken ct = default)
    {
        var conn = await this.GetConnection(ct).ConfigureAwait(false);
        var paths = await conn
            .GetObjectPathArrayProperty(devicePath, NmConstants.WirelessInterface, "AccessPoints")
            .ConfigureAwait(false);

        var results = new List<NmAccessPoint>(paths.Length);
        foreach (var path in paths)
        {
            var ap = await this.ReadAccessPoint(path, ct).ConfigureAwait(false);
            if (ap != null)
                results.Add(ap);
        }
        return results;
    }


    public async Task<NmAccessPoint?> ReadAccessPoint(string path, CancellationToken ct = default)
    {
        if (path == NmConstants.NullPath)
            return null;

        var conn = await this.GetConnection(ct).ConfigureAwait(false);
        try
        {
            var ssid = await conn.GetByteArrayProperty(path, NmConstants.AccessPointInterface, "Ssid").ConfigureAwait(false);
            var strength = await conn.GetByteProperty(path, NmConstants.AccessPointInterface, "Strength").ConfigureAwait(false);
            var frequency = await conn.GetUInt32Property(path, NmConstants.AccessPointInterface, "Frequency").ConfigureAwait(false);
            var hwAddress = await conn.GetStringProperty(path, NmConstants.AccessPointInterface, "HwAddress").ConfigureAwait(false);
            var flags = await conn.GetUInt32Property(path, NmConstants.AccessPointInterface, "Flags").ConfigureAwait(false);
            var wpaFlags = await conn.GetUInt32Property(path, NmConstants.AccessPointInterface, "WpaFlags").ConfigureAwait(false);
            var rsnFlags = await conn.GetUInt32Property(path, NmConstants.AccessPointInterface, "RsnFlags").ConfigureAwait(false);

            return new NmAccessPoint(
                path,
                // NetworkManager carries the SSID as raw bytes because 802.11 does not require it
                // to be text; UTF-8 is what everything in practice uses
                Encoding.UTF8.GetString(ssid),
                String.IsNullOrEmpty(hwAddress) ? null : hwAddress,
                strength,
                frequency,
                ToSecurity((NmApFlags)flags, (NmApSecurity)wpaFlags, (NmApSecurity)rsnFlags)
            );
        }
        catch (DBusErrorReplyException)
        {
            // an access point that aged out between listing and reading - it is gone, not an error
            return null;
        }
    }


    /// <remarks>
    /// NetworkManager reports the beacon flags and the WPA and RSN information elements separately.
    /// RSN is the WPA2/WPA3 element, so it is checked first: a network in a WPA2/WPA3 transition
    /// mode populates both, and reporting the WPA half would understate it.
    /// </remarks>
    public static WifiSecurity ToSecurity(NmApFlags flags, NmApSecurity wpa, NmApSecurity rsn)
    {
        if (rsn.HasFlag(NmApSecurity.KeyMgmtSae))
            return WifiSecurity.Wpa3Psk;

        if (rsn.HasFlag(NmApSecurity.KeyMgmt8021X) ||
            rsn.HasFlag(NmApSecurity.KeyMgmtEapSuiteB192) ||
            wpa.HasFlag(NmApSecurity.KeyMgmt8021X))
            return WifiSecurity.Enterprise;

        if (rsn.HasFlag(NmApSecurity.KeyMgmtOwe) || rsn.HasFlag(NmApSecurity.KeyMgmtOweTransition))
            return WifiSecurity.Owe;

        if (rsn.HasFlag(NmApSecurity.KeyMgmtPsk))
            return WifiSecurity.Wpa2Psk;

        if (wpa.HasFlag(NmApSecurity.KeyMgmtPsk))
            return WifiSecurity.WpaPsk;

        // privacy with neither a WPA nor an RSN element left is WEP by elimination
        if (flags.HasFlag(NmApFlags.Privacy) && wpa == NmApSecurity.None && rsn == NmApSecurity.None)
            return WifiSecurity.Wep;

        return WifiSecurity.Open;
    }


    /// <summary>
    /// Maps a saved profile's <c>802-11-wireless-security.key-mgmt</c> to a scheme.
    /// </summary>
    /// <remarks>
    /// Far less guesswork than <see cref="ToSecurity(NmApFlags, NmApSecurity, NmApSecurity)"/> -
    /// a profile names its key management outright rather than advertising cipher bits. An absent
    /// security group means the profile has no authentication at all, and "none" is NetworkManager's
    /// confusing spelling of WEP, where the key lives in <c>wep-key0</c> rather than <c>psk</c>.
    /// </remarks>
    public static WifiSecurity ToSecurity(string? keyManagement) => keyManagement switch
    {
        null => WifiSecurity.Open,
        "none" => WifiSecurity.Wep,
        "owe" => WifiSecurity.Owe,
        "sae" => WifiSecurity.Wpa3Psk,
        "wpa-psk" => WifiSecurity.Wpa2Psk,
        "wpa-eap" => WifiSecurity.Enterprise,
        "wpa-eap-suite-b-192" => WifiSecurity.Enterprise,
        "ieee8021x" => WifiSecurity.Enterprise,
        _ => WifiSecurity.Unknown
    };


    public async Task<NmAccessPoint?> GetActiveAccessPoint(string devicePath, CancellationToken ct = default)
    {
        var conn = await this.GetConnection(ct).ConfigureAwait(false);
        var path = await conn
            .GetObjectPathProperty(devicePath, NmConstants.WirelessInterface, "ActiveAccessPoint")
            .ConfigureAwait(false);

        return await this.ReadAccessPoint(path, ct).ConfigureAwait(false);
    }


    public async Task<NmIpConfig?> GetIp4Config(string devicePath, CancellationToken ct = default)
    {
        var conn = await this.GetConnection(ct).ConfigureAwait(false);
        var path = await conn
            .GetObjectPathProperty(devicePath, NmConstants.DeviceInterface, "Ip4Config")
            .ConfigureAwait(false);

        if (path == NmConstants.NullPath)
            return null;

        var addressData = await conn.GetDictArrayProperty(path, NmConstants.Ip4ConfigInterface, "AddressData").ConfigureAwait(false);
        var nameserverData = await conn.GetDictArrayProperty(path, NmConstants.Ip4ConfigInterface, "NameserverData").ConfigureAwait(false);
        var gateway = await conn.GetStringProperty(path, NmConstants.Ip4ConfigInterface, "Gateway").ConfigureAwait(false);

        return new NmIpConfig(
            addressData.Select(x => ReadAddress(x, "address")).Where(x => x != null).ToArray()!,
            nameserverData.Select(x => ReadAddress(x, "address")).Where(x => x != null).ToArray()!,
            String.IsNullOrEmpty(gateway) ? null : IPAddress.Parse(gateway),
            addressData.Count == 0 ? 0 : (int)ReadUInt(addressData[0], "prefix")
        );
    }


    static IPAddress? ReadAddress(Dictionary<string, VariantValue> entry, string key)
        => entry.TryGetValue(key, out var value) && IPAddress.TryParse(value.GetString(), out var parsed)
            ? parsed
            : null;


    static uint ReadUInt(Dictionary<string, VariantValue> entry, string key)
        => entry.TryGetValue(key, out var value) ? value.GetUInt32() : 0;


    /// <summary>
    /// Adds a connection profile and brings it up on a device, returning the active connection path.
    /// </summary>
    /// <param name="volatile">
    /// Ask NetworkManager to forget the profile once it goes down. Uses AddAndActivateConnection2,
    /// which arrived in NetworkManager 1.16 - older daemons fall back to the persisting call.
    /// </param>
    public async Task<string> AddAndActivate(
        NmConnectionSettings settings,
        string devicePath,
        string specificObject,
        bool @volatile,
        CancellationToken ct = default
    )
    {
        var conn = await this.GetConnection(ct).ConfigureAwait(false);

        if (@volatile)
        {
            try
            {
                return await this.AddAndActivate2(conn, settings, devicePath, specificObject).ConfigureAwait(false);
            }
            catch (DBusErrorReplyException ex) when (IsUnknownMethod(ex))
            {
                // pre-1.16 daemon: the profile will be saved, which is the documented fallback.
                // Any other refusal (bad passphrase, polkit, no AP mode) propagates - retrying it with
                // the persisting call would prompt again and leave a saved profile behind
            }
        }

        var writer = conn.GetMessageWriter();
        writer.WriteMethodCallHeader(
            destination: NmConstants.Service,
            path: NmConstants.RootPath,
            @interface: NmConstants.ManagerInterface,
            member: "AddAndActivateConnection",
            signature: "a{sa{sv}}oo"
        );
        writer.WriteConnectionSettings(settings);
        writer.WriteObjectPath(devicePath);
        writer.WriteObjectPath(specificObject);

        return await conn.CallMethodAsync(
            writer.CreateMessage(),
            static (Message reply, object? _) =>
            {
                var reader = reply.GetBodyReader();
                reader.ReadObjectPathAsString();          // the saved profile
                return reader.ReadObjectPathAsString();   // the active connection
            }
        ).ConfigureAwait(false);
    }


    /// <summary>True when the daemon does not implement the method at all - an older NetworkManager.</summary>
    internal static bool IsUnknownMethod(DBusErrorReplyException ex)
        => ex.ErrorName is "org.freedesktop.DBus.Error.UnknownMethod" or "org.freedesktop.DBus.Error.UnknownInterface";


    async Task<string> AddAndActivate2(DBusConnection conn, NmConnectionSettings settings, string devicePath, string specificObject)
    {
        var writer = conn.GetMessageWriter();
        writer.WriteMethodCallHeader(
            destination: NmConstants.Service,
            path: NmConstants.RootPath,
            @interface: NmConstants.ManagerInterface,
            member: "AddAndActivateConnection2",
            signature: "a{sa{sv}}ooa{sv}"
        );
        writer.WriteConnectionSettings(settings);
        writer.WriteObjectPath(devicePath);
        writer.WriteObjectPath(specificObject);
        writer.WriteDictionary(new Dictionary<string, VariantValue>
        {
            ["persist"] = VariantValue.String("volatile")
        });

        return await conn.CallMethodAsync(
            writer.CreateMessage(),
            static (Message reply, object? _) =>
            {
                var reader = reply.GetBodyReader();
                reader.ReadObjectPathAsString();
                return reader.ReadObjectPathAsString();
            }
        ).ConfigureAwait(false);
    }


    /// <summary>
    /// Brings up a profile NetworkManager already has saved, returning the active connection path.
    /// </summary>
    public async Task<string> Activate(string connectionPath, string devicePath, CancellationToken ct = default)
    {
        var conn = await this.GetConnection(ct).ConfigureAwait(false);
        var writer = conn.GetMessageWriter();
        writer.WriteMethodCallHeader(
            destination: NmConstants.Service,
            path: NmConstants.RootPath,
            @interface: NmConstants.ManagerInterface,
            member: "ActivateConnection",
            signature: "ooo"
        );
        writer.WriteObjectPath(connectionPath);
        writer.WriteObjectPath(devicePath);

        // "/" is NetworkManager's null - let it pick the access point itself
        writer.WriteObjectPath(NmConstants.NullPath);

        return await conn.CallMethodAsync(
            writer.CreateMessage(),
            static (Message reply, object? _) => reply.GetBodyReader().ReadObjectPathAsString()
        ).ConfigureAwait(false);
    }


    /// <summary>Every saved profile the daemon holds, of any type - not just Wi-Fi.</summary>
    public async Task<IReadOnlyList<string>> ListConnections(CancellationToken ct = default)
    {
        var conn = await this.GetConnection(ct).ConfigureAwait(false);
        var msg = conn.CreateMethodCall(NmConstants.SettingsPath, NmConstants.SettingsInterface, "ListConnections");

        return await conn.CallMethodAsync(
            msg,
            static (Message reply, object? _) => reply
                .GetBodyReader()
                .ReadArrayOfObjectPath()
                .Select(x => x.ToString())
                .ToArray()
        ).ConfigureAwait(false);
    }


    /// <summary>
    /// Reads a saved profile's settings - the same <c>a{sa{sv}}</c> shape that creates one.
    /// </summary>
    /// <remarks>
    /// Secrets are never included; <c>GetSecrets</c> is a separate, polkit-gated call this library
    /// has no reason to make.
    /// </remarks>
    public async Task<Dictionary<string, Dictionary<string, VariantValue>>> GetConnectionSettings(
        string connectionPath,
        CancellationToken ct = default
    )
    {
        var conn = await this.GetConnection(ct).ConfigureAwait(false);
        var msg = conn.CreateMethodCall(connectionPath, NmConstants.SettingsConnectionInterface, "GetSettings");

        return await conn.CallMethodAsync(
            msg,
            static (Message reply, object? _) =>
            {
                var reader = reply.GetBodyReader();
                var groups = new Dictionary<string, Dictionary<string, VariantValue>>();

                var end = reader.ReadDictionaryStart();
                while (reader.HasNext(end))
                {
                    var name = reader.ReadString();
                    groups[name] = reader.ReadDictionaryOfStringToVariantValue();
                }
                return groups;
            }
        ).ConfigureAwait(false);
    }


    /// <summary>Deletes a saved profile. Goes through polkit.</summary>
    public async Task DeleteConnection(string connectionPath, CancellationToken ct = default)
    {
        var conn = await this.GetConnection(ct).ConfigureAwait(false);
        var msg = conn.CreateMethodCall(connectionPath, NmConstants.SettingsConnectionInterface, "Delete");
        await conn.CallMethodAsync(msg).ConfigureAwait(false);
    }


    public async Task Deactivate(string activeConnectionPath, CancellationToken ct = default)
    {
        var conn = await this.GetConnection(ct).ConfigureAwait(false);
        var writer = conn.GetMessageWriter();
        writer.WriteMethodCallHeader(
            destination: NmConstants.Service,
            path: NmConstants.RootPath,
            @interface: NmConstants.ManagerInterface,
            member: "DeactivateConnection",
            signature: "o"
        );
        writer.WriteObjectPath(activeConnectionPath);

        await conn.CallMethodAsync(writer.CreateMessage()).ConfigureAwait(false);
    }


    public async Task<string> GetActiveConnection(string devicePath, CancellationToken ct = default)
    {
        var conn = await this.GetConnection(ct).ConfigureAwait(false);
        return await conn
            .GetObjectPathProperty(devicePath, NmConstants.DeviceInterface, "ActiveConnection")
            .ConfigureAwait(false);
    }


    /// <summary>
    /// The NM_ACTIVE_CONNECTION_STATE of an active connection, or null once NetworkManager has removed
    /// the object (it does that when the connection goes down).
    /// </summary>
    public async Task<uint?> GetActiveConnectionState(string activeConnectionPath, CancellationToken ct = default)
    {
        var conn = await this.GetConnection(ct).ConfigureAwait(false);
        try
        {
            return await conn
                .GetUInt32Property(activeConnectionPath, NmConstants.ActiveConnectionInterface, "State")
                .ConfigureAwait(false);
        }
        catch (DBusErrorReplyException ex) when (ex.ErrorName is "org.freedesktop.DBus.Error.UnknownObject" or "org.freedesktop.DBus.Error.UnknownMethod" or "org.freedesktop.DBus.Error.InvalidArgs")
        {
            return null;
        }
    }


    public async Task<uint> GetDeviceState(string devicePath, CancellationToken ct = default)
    {
        var conn = await this.GetConnection(ct).ConfigureAwait(false);
        return await conn
            .GetUInt32Property(devicePath, NmConstants.DeviceInterface, "State")
            .ConfigureAwait(false);
    }


    public async Task<bool> GetWirelessEnabled(CancellationToken ct = default)
    {
        var conn = await this.GetConnection(ct).ConfigureAwait(false);
        return await conn
            .GetBoolProperty(NmConstants.RootPath, NmConstants.ManagerInterface, "WirelessEnabled")
            .ConfigureAwait(false);
    }


    public async Task SetWirelessEnabled(bool enabled, CancellationToken ct = default)
    {
        var conn = await this.GetConnection(ct).ConfigureAwait(false);
        await conn
            .SetBoolProperty(NmConstants.RootPath, NmConstants.ManagerInterface, "WirelessEnabled", enabled)
            .ConfigureAwait(false);
    }


    /// <summary>
    /// Adds both watches on one connection and hands back that connection's disconnect, so the caller
    /// knows when they are dead.
    /// </summary>
    public async Task<NmWatch> Watch(Action onChanged, CancellationToken ct = default)
    {
        var conn = await this.GetConnection(ct).ConfigureAwait(false);
        var lost = WhenLost(conn);

        var properties = await WatchPropertiesChanged(conn, onChanged).ConfigureAwait(false);
        try
        {
            var owner = await this.WatchNetworkManagerRestart(conn, onChanged).ConfigureAwait(false);
            return new NmWatch([properties, owner], lost);
        }
        catch
        {
            properties.Dispose();
            throw;
        }
    }


    static async Task<Exception?> WhenLost(DBusConnection conn)
    {
        try
        {
            return await conn.DisconnectedAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return ex;
        }
    }


    /// <summary>
    /// Watches every PropertiesChanged signal NetworkManager emits.
    /// </summary>
    /// <remarks>
    /// Deliberately unfiltered by path. Wi-Fi state moves across the manager, the device and the
    /// IP4Config objects, and the IP4Config path itself changes on every new lease - so matching on
    /// a path would miss exactly the changes worth hearing about. The caller de-duplicates.
    /// </remarks>
    static async Task<IDisposable> WatchPropertiesChanged(DBusConnection conn, Action onChanged)
    {
        var rule = new MatchRule
        {
            Type = MessageType.Signal,
            Sender = NmConstants.Service,
            Interface = NmConstants.PropertiesInterface,
            Member = "PropertiesChanged"
        };

        return await conn.AddMatchAsync(
            rule,
            static (Message msg, object? _) => msg,
            static (MessageNotification n) =>
            {
                // IsCompletion first: on a value notification reading Exception throws, and a
                // handler that throws disconnects the whole connection (CLAUDE.md, D-Bus rule 3)
                if (n.IsCompletion)
                    return;

                try
                {
                    ((Action)n.State!).Invoke();
                }
                catch
                {
                    // never let a subscriber's failure take the shared connection down
                }
            },
            emitOnCapturedContext: false,
            ObserverFlags.None,
            onChanged
        ).ConfigureAwait(false);
    }


    /// <summary>
    /// Watches the bus for NetworkManager's name changing hands. A restarted daemon keeps the bus
    /// connection alive but renumbers every object, so the cached device path is dropped and the
    /// network re-read.
    /// </summary>
    async Task<IDisposable> WatchNetworkManagerRestart(DBusConnection conn, Action onChanged)
    {
        var rule = new MatchRule
        {
            Type = MessageType.Signal,
            Sender = "org.freedesktop.DBus",
            Path = "/org/freedesktop/DBus",
            Interface = "org.freedesktop.DBus",
            Member = "NameOwnerChanged",
            Arg0 = NmConstants.Service
        };

        return await conn.AddMatchAsync(
            rule,
            static (Message msg, object? _) => msg,
            static (MessageNotification n) =>
            {
                if (n.IsCompletion)
                    return;

                try
                {
                    var (client, callback) = ((NmClient, Action))n.State!;
                    client.ForgetDevice();
                    callback.Invoke();
                }
                catch
                {
                    // never let a subscriber's failure take the shared connection down
                }
            },
            emitOnCapturedContext: false,
            ObserverFlags.None,
            (this, onChanged)
        ).ConfigureAwait(false);
    }


    public ValueTask DisposeAsync()
    {
        this.connection?.Dispose();
        this.connection = null;
        return ValueTask.CompletedTask;
    }
}
