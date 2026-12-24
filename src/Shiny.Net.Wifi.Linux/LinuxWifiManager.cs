using System.Net;
using System.Text;
using Microsoft.Extensions.Logging;
using Shiny.Net.Wifi.Internals;
using Shiny.Net.Wifi.NetworkManager;
using Tmds.DBus.Protocol;

namespace Shiny.Net.Wifi;


/// <summary>
/// Linux Wi-Fi through NetworkManager over the D-Bus system bus - the fullest implementation of
/// this API, since NetworkManager exposes everything an app might want and gates none of it behind
/// a store review.
/// </summary>
/// <remarks>
/// <para>Requires a running NetworkManager (the default on Ubuntu, Fedora, Debian desktop and
/// Raspberry Pi OS; not on a systemd-networkd or netplan-only server). Scanning and reading state
/// need no privileges. Connecting, disconnecting and toggling the radio go through polkit, which on
/// a desktop prompts the user and in a headless session needs a rule granting
/// <c>org.freedesktop.NetworkManager.network-control</c>.</para>
/// <para>D-Bus is asynchronous throughout, which <see cref="GetCurrentNetwork"/> can simply await -
/// there is no cache to prime and no round trip to block on.</para>
/// </remarks>
public class LinuxWifiManager(ILogger<LinuxWifiManager> logger) : AbstractWifiManager(logger), IAsyncDisposable
{
    readonly NmClient client = new();
    readonly INmWifiWatchSource? watchOverride;
    CancellationTokenSource? listenCancel;
    int readScheduled;


    /// <summary>Watches added on something that is not a real bus - tests only.</summary>
    internal LinuxWifiManager(ILogger<LinuxWifiManager> logger, INmWifiWatchSource watches) : this(logger)
        => this.watchOverride = watches;


    INmWifiWatchSource Watches => this.watchOverride ?? this.client;


    /// <summary>The first wait before subscribing again after the bus dropped; doubles per failed attempt.</summary>
    internal TimeSpan ResubscribeDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>The longest wait between attempts to subscribe again while the bus is unavailable.</summary>
    internal TimeSpan MaxResubscribeDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a burst of signals is gathered into one re-read. NetworkManager emits a
    /// PropertiesChanged per property and per object - every access point's signal strength included -
    /// and each re-read is several D-Bus round trips.
    /// </summary>
    internal TimeSpan CoalesceDelay { get; set; } = TimeSpan.FromMilliseconds(150);


    public override WifiCapabilities Capabilities =>
        WifiCapabilities.Scan |
        WifiCapabilities.Connect |
        WifiCapabilities.Disconnect |
        WifiCapabilities.CurrentNetwork |
        WifiCapabilities.RadioState |
        WifiCapabilities.RadioToggle |
        WifiCapabilities.KnownNetworks |
        WifiCapabilities.ForgetNetwork |
        WifiCapabilities.ConnectKnownNetwork;


    public override async Task<WifiNetworkInfo?> GetCurrentNetwork(CancellationToken ct = default)
    {
        try
        {
            return await this.Read(ct).ConfigureAwait(false);
        }
        catch (DBusExceptionBase ex)
        {
            // NetworkManager not being reachable is the same answer as no Wi-Fi device: nothing to
            // report. A genuine protocol failure still propagates. The device path may be what went
            // stale (a NetworkManager restart renumbers its objects), so the next read looks it up again.
            this.Watches.ForgetDevice();
            logger.WifiError(ex, "Could not read the current network from NetworkManager");
            return null;
        }
    }


    async Task<WifiNetworkInfo?> Read(CancellationToken ct)
    {
        var device = await this.client.GetWifiDevicePath(ct).ConfigureAwait(false);
        var state = await this.client.GetDeviceState(device, ct).ConfigureAwait(false);
        if (state != NmConstants.DeviceStateActivated)
            return null;

        var name = await this.client.GetInterfaceName(device, ct).ConfigureAwait(false);
        var ap = await this.client.GetActiveAccessPoint(device, ct).ConfigureAwait(false);
        var ip = await this.client.GetIp4Config(device, ct).ConfigureAwait(false);

        return new WifiNetworkInfo
        {
            InterfaceName = name,
            Ssid = ap?.Ssid,
            Bssid = ap?.Bssid,
            Security = ap?.Security ?? WifiSecurity.Unknown,
            IpAddresses = ip?.Addresses ?? Array.Empty<IPAddress>(),
            DnsAddresses = ip?.Nameservers ?? Array.Empty<IPAddress>(),
            Gateway = ip?.Gateway,
            SubnetMask = ip == null || ip.PrefixLength == 0 ? null : ToMask(ip.PrefixLength),
            // NetworkManager reports a 0-100 quality rather than an RSSI, and there is no lossless
            // way back to dBm - so the percentage is authoritative here and dBm stays null
            SignalStrengthPercent = ap?.Strength,
            FrequencyMhz = ap == null ? null : (int)ap.FrequencyMhz
        };
    }


    protected override void StartListening()
    {
        var cancel = new CancellationTokenSource();
        this.listenCancel = cancel;
        _ = this.Listen(cancel);
    }


    protected override void StopListening()
    {
        // the loop owns the source and disposes it once it has seen the cancellation
        var cancel = Interlocked.Exchange(ref this.listenCancel, null);
        cancel?.Cancel();
    }


    /// <summary>
    /// Keeps the watch alive for as long as anyone listens. A match rule dies with its D-Bus
    /// connection, so when the bus drops the dead handles are disposed and the watch added again on a
    /// new connection - backing off from <see cref="ResubscribeDelay"/> to <see cref="MaxResubscribeDelay"/>
    /// while the bus is unavailable - and the network is re-read, because a change may have been
    /// missed in between.
    /// </summary>
    async Task Listen(CancellationTokenSource cancel)
    {
        var ct = cancel.Token;
        var delay = this.ResubscribeDelay;
        var resubscribing = false;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var watch = await this.TryWatch(ct).ConfigureAwait(false);
                if (watch != null)
                {
                    delay = this.ResubscribeDelay;
                    if (resubscribing)
                        this.RaiseChangedIfDifferent();

                    resubscribing = true;
                    await this.WaitForLoss(watch, ct).ConfigureAwait(false);

                    // whatever dropped the bus may also have restarted NetworkManager
                    this.Watches.ForgetDevice();
                }
                await Task.Delay(delay, ct).ConfigureAwait(false);
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, this.MaxResubscribeDelay.Ticks));
            }
        }
        catch (OperationCanceledException)
        {
            // StopListening
        }
        finally
        {
            cancel.Dispose();
        }
    }


    async Task<NmWatch?> TryWatch(CancellationToken ct)
    {
        try
        {
            var watch = await this.Watches.Watch(this.OnSignal, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested)
            {
                // StopListening ran while the subscription was in flight
                watch.Dispose();
                return null;
            }
            logger.WatcherStarted("NetworkManager PropertiesChanged");
            return watch;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            logger.WifiError(ex, "Could not subscribe to NetworkManager property changes - retrying");
            return null;
        }
    }


    /// <summary>Returns once the watch's connection drops or listening stops, with the dead handles disposed either way.</summary>
    async Task WaitForLoss(NmWatch watch, CancellationToken ct)
    {
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = ct.Register(static x => ((TaskCompletionSource)x!).TrySetResult(), stopped);
        try
        {
            var first = await Task.WhenAny(watch.Lost, stopped.Task).ConfigureAwait(false);
            if (first == watch.Lost)
                logger.WifiError(watch.Lost.Result ?? new WifiException("The D-Bus connection closed"), "Lost the D-Bus connection - watching NetworkManager again");
        }
        finally
        {
            watch.Dispose();
        }
    }


    /// <summary>
    /// Gathers a burst of signals into one re-read <see cref="CoalesceDelay"/> later. The flag is
    /// cleared before the read starts, so a signal that lands during the read schedules another and
    /// nothing is missed.
    /// </summary>
    void OnSignal()
    {
        if (Interlocked.Exchange(ref this.readScheduled, 1) == 0)
            _ = this.ReadAfterDelay();
    }


    async Task ReadAfterDelay()
    {
        try
        {
            await Task.Delay(this.CoalesceDelay).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref this.readScheduled, 0);

            // a read after the last subscriber left would leave a stale "last seen" behind, and the
            // next subscriber's first read would then match it and publish nothing
            if (Volatile.Read(ref this.listenCancel) != null)
                this.RaiseChangedIfDifferent();
        }
    }


    /// <remarks>
    /// There is nothing to ask for. NetworkManager reads freely and gates the mutating calls behind
    /// polkit, which prompts at the point of use rather than up front.
    /// </remarks>
    public override async Task<AccessState> RequestAccess(CancellationToken ct = default)
    {
        try
        {
            await this.client.GetWifiDevicePath(ct).ConfigureAwait(false);
            return await this.client.GetWirelessEnabled(ct).ConfigureAwait(false)
                ? AccessState.Available
                : AccessState.Disabled;
        }
        catch (WifiException)
        {
            return AccessState.NotSupported;
        }
        catch (DBusExceptionBase ex)
        {
            logger.WifiError(ex, "NetworkManager is not reachable on the system bus");
            return AccessState.NotSupported;
        }
    }


    public override async Task<IReadOnlyList<WifiNetwork>> Scan(CancellationToken ct = default)
    {
        var device = await this.client.GetWifiDevicePath(ct).ConfigureAwait(false);

        try
        {
            await this.client.RequestScan(device, ct).ConfigureAwait(false);

            // NetworkManager has no "scan finished" reply - the AccessPoints property fills in over
            // the following seconds, so this waits out a typical full-band sweep before reading
            await Task.Delay(TimeSpan.FromSeconds(4), ct).ConfigureAwait(false);
        }
        catch (DBusExceptionBase ex)
        {
            // a scan requested within ~10s of the last one is refused; the cached list is still good
            logger.WifiError(ex, "NetworkManager refused the scan request - reading cached access points");
        }

        var points = await this.client.GetAccessPoints(device, ct).ConfigureAwait(false);

        var results = points
            .Select(x => new WifiNetwork
            {
                Ssid = x.Ssid,
                Bssid = x.Bssid,
                Security = x.Security,
                SignalStrengthPercent = x.Strength,
                FrequencyMhz = (int)x.FrequencyMhz,
                IsHidden = x.Ssid.Length == 0
            })
            .OrderByDescending(x => x.SignalStrengthPercent)
            .ToArray();

        logger.ScanCompleted(results.Length);
        return results;
    }


    public override async Task<WifiNetworkInfo> Connect(WifiConnectionRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        logger.Connecting(request.Ssid);

        var device = await this.client.GetWifiDevicePath(ct).ConfigureAwait(false);
        var settings = BuildStationSettings(request);

        // the "specific object" pins the activation to one access point; "/" lets NetworkManager
        // pick the strongest BSSID for the SSID, which is what you want unless a BSSID was named
        var specific = NmConstants.NullPath;
        if (request.Bssid != null)
        {
            var points = await this.client.GetAccessPoints(device, ct).ConfigureAwait(false);
            specific = points
                .FirstOrDefault(x => String.Equals(x.Bssid, request.Bssid, StringComparison.OrdinalIgnoreCase))?
                .Path ?? NmConstants.NullPath;
        }

        try
        {
            await this.client
                .AddAndActivate(settings, device, specific, !request.Remember, ct)
                .ConfigureAwait(false);
        }
        catch (DBusExceptionBase ex)
        {
            throw new WifiConnectionException($"NetworkManager refused to join '{request.Ssid}' - {ex.Describe()}", ex);
        }

        return await this
            .WaitForAddress(request.Ssid, request.Timeout ?? TimeSpan.FromSeconds(30), ct)
            .ConfigureAwait(false);
    }


    internal static NmConnectionSettings BuildStationSettings(WifiConnectionRequest request)
    {
        var settings = new NmConnectionSettings();

        var connection = settings.Group("connection");
        connection["id"] = VariantValue.String(request.Ssid);
        connection["type"] = VariantValue.String("802-11-wireless");
        connection["autoconnect"] = VariantValue.Bool(request.Remember);

        var wireless = settings.Group("802-11-wireless");
        wireless["ssid"] = VariantValue.Array(Encoding.UTF8.GetBytes(request.Ssid));
        wireless["mode"] = VariantValue.String("infrastructure");
        wireless["hidden"] = VariantValue.Bool(request.IsHidden);

        if (request.Passphrase != null && request.Security == WifiSecurity.Wep)
        {
            // "none" is NetworkManager's spelling of static WEP; the key goes in wep-key0, and
            // type 1 takes it as the 10/26 hex digit or 5/13 character key itself
            var security = settings.Group("802-11-wireless-security");
            security["key-mgmt"] = VariantValue.String("none");
            security["wep-key0"] = VariantValue.String(request.Passphrase);
            security["wep-key-type"] = VariantValue.UInt32(1);
        }
        else if (request.Passphrase != null)
        {
            var security = settings.Group("802-11-wireless-security");
            security["key-mgmt"] = VariantValue.String(request.Security == WifiSecurity.Wpa3Psk ? "sae" : "wpa-psk");
            security["psk"] = VariantValue.String(request.Passphrase);
        }
        else if (request.Security == WifiSecurity.Owe)
        {
            var security = settings.Group("802-11-wireless-security");
            security["key-mgmt"] = VariantValue.String("owe");
        }

        return settings;
    }


    /// <remarks>
    /// Always asks the device what is active now. A path remembered from the last
    /// <see cref="Connect(WifiConnectionRequest, CancellationToken)"/> goes stale as soon as anything
    /// else (the user, autoconnect, a roam to another profile) changes the network.
    /// </remarks>
    public override async Task Disconnect(CancellationToken ct = default)
    {
        var device = await this.client.GetWifiDevicePath(ct).ConfigureAwait(false);
        var path = await this.client.GetActiveConnection(device, ct).ConfigureAwait(false);

        if (String.IsNullOrEmpty(path) || path == NmConstants.NullPath)
            return;

        try
        {
            await this.client.Deactivate(path, ct).ConfigureAwait(false);
        }
        catch (DBusErrorReplyException ex) when (IsAlreadyGone(ex))
        {
            // it went down on its own between the read and the call
        }
        catch (DBusExceptionBase ex)
        {
            throw new WifiPermissionException($"NetworkManager refused to disconnect - {ex.Describe()}. This needs the polkit action org.freedesktop.NetworkManager.network-control", ex);
        }
    }


    /// <summary>True when the connection being deactivated is no longer there to deactivate.</summary>
    internal static bool IsAlreadyGone(DBusErrorReplyException ex)
        => ex.ErrorName is NmClient.ConnectionNotActiveError or "org.freedesktop.DBus.Error.UnknownObject";


    /// <remarks>
    /// The only platform here where the id is a real handle rather than a name: NetworkManager
    /// stamps every profile with a UUID, so two saved profiles for the same SSID stay distinct and
    /// the right one is activated. The passphrase stays in the daemon's secret store throughout.
    /// </remarks>
    public override async Task<WifiNetworkInfo> Connect(string knownNetworkId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(knownNetworkId);

        var known = await this.FindConnection(knownNetworkId, ct).ConfigureAwait(false)
            ?? throw new WifiConnectionException($"No saved network with id '{knownNetworkId}'");

        logger.Connecting(known.Network.Ssid);
        var device = await this.client.GetWifiDevicePath(ct).ConfigureAwait(false);

        try
        {
            await this.client
                .Activate(known.Path, device, ct)
                .ConfigureAwait(false);
        }
        catch (DBusExceptionBase ex)
        {
            throw new WifiConnectionException($"NetworkManager refused to activate '{known.Network.Ssid}' - {ex.Describe()}", ex);
        }

        return await this
            .WaitForAddress(known.Network.Ssid, TimeSpan.FromSeconds(30), ct)
            .ConfigureAwait(false);
    }


    /// <remarks>
    /// Every Wi-Fi profile the daemon holds, whoever created it. Non-Wi-Fi profiles - ethernet,
    /// VPN, bridges - are filtered out on the connection type rather than on whether they happen
    /// to carry an SSID.
    /// </remarks>
    public override async Task<IReadOnlyList<KnownWifiNetwork>> GetKnownNetworks(CancellationToken ct = default)
    {
        var results = (await this.ReadConnections(ct).ConfigureAwait(false))
            .Select(x => x.Network)
            .ToList();

        logger.KnownNetworksRead(results.Count);
        return results;
    }


    public override async Task Forget(string knownNetworkId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(knownNetworkId);

        var known = await this.FindConnection(knownNetworkId, ct).ConfigureAwait(false);
        if (known == null)
            return;

        logger.Forgetting(knownNetworkId);
        try
        {
            await this.client.DeleteConnection(known.Path, ct).ConfigureAwait(false);
        }
        catch (DBusExceptionBase ex)
        {
            throw new WifiPermissionException($"NetworkManager refused to delete '{known.Network.Ssid}' - {ex.Describe()}. This needs the polkit action org.freedesktop.NetworkManager.settings.modify.system", ex);
        }
    }


    sealed record SavedConnection(string Path, KnownWifiNetwork Network);


    async Task<SavedConnection?> FindConnection(string id, CancellationToken ct)
        => (await this.ReadConnections(ct).ConfigureAwait(false))
            .FirstOrDefault(x => x.Network.Id == id);


    /// <remarks>
    /// One D-Bus round trip per profile - NetworkManager has no bulk read - so a machine with a
    /// long connection history spends a moment here.
    /// </remarks>
    async Task<List<SavedConnection>> ReadConnections(CancellationToken ct)
    {
        var paths = await this.client.ListConnections(ct).ConfigureAwait(false);
        var results = new List<SavedConnection>();

        foreach (var path in paths)
        {
            var saved = await this.ReadConnection(path, ct).ConfigureAwait(false);
            if (saved != null)
                results.Add(saved);
        }
        return results;
    }


    async Task<SavedConnection?> ReadConnection(string path, CancellationToken ct)
    {
        Dictionary<string, Dictionary<string, VariantValue>> groups;
        try
        {
            groups = await this.client.GetConnectionSettings(path, ct).ConfigureAwait(false);
        }
        catch (DBusExceptionBase ex)
        {
            // a profile can vanish between the listing and the read, and one owned by another user
            // may be unreadable - neither is worth failing the whole listing over
            logger.WifiError(ex, $"Could not read the saved profile at {path}");
            return null;
        }

        if (!groups.TryGetValue("connection", out var connection))
            return null;

        if (ReadString(connection, "type") != "802-11-wireless")
            return null;

        groups.TryGetValue("802-11-wireless", out var wireless);

        var ssid = ReadSsid(wireless) ?? ReadString(connection, "id");
        if (String.IsNullOrEmpty(ssid))
            return null;

        var uuid = ReadString(connection, "uuid");
        if (String.IsNullOrEmpty(uuid))
            return null;

        groups.TryGetValue("802-11-wireless-security", out var security);

        return new SavedConnection(path, new KnownWifiNetwork
        {
            Id = uuid,
            Ssid = ssid,
            Security = NmClient.ToSecurity(ReadString(security, "key-mgmt")),
            IsHidden = wireless != null && wireless.TryGetValue("hidden", out var hidden) && hidden.GetBool()
        });
    }


    static string? ReadString(Dictionary<string, VariantValue>? group, string key)
        => group != null && group.TryGetValue(key, out var value) ? value.GetString() : null;


    /// <remarks>
    /// The SSID is stored as raw bytes because it is not required to be UTF-8. A profile whose name
    /// is not decodable falls back to the connection id, which always is.
    /// </remarks>
    static string? ReadSsid(Dictionary<string, VariantValue>? wireless)
    {
        if (wireless == null || !wireless.TryGetValue("ssid", out var value))
            return null;

        var bytes = value.GetArray<byte>();
        return bytes.Length == 0 ? null : Encoding.UTF8.GetString(bytes);
    }


    public override Task<bool> GetRadioEnabled(CancellationToken ct = default)
        => this.client.GetWirelessEnabled(ct);


    public override async Task SetRadioEnabled(bool enabled, CancellationToken ct = default)
    {
        try
        {
            await this.client.SetWirelessEnabled(enabled, ct).ConfigureAwait(false);
            logger.RadioToggled(enabled);
        }
        catch (DBusExceptionBase ex)
        {
            throw new WifiPermissionException($"NetworkManager refused to switch the Wi-Fi radio - {ex.Describe()}. This needs the polkit action org.freedesktop.NetworkManager.enable-disable-wifi", ex);
        }
    }


    internal static IPAddress ToMask(int prefixLength)
    {
        var mask = prefixLength == 0 ? 0u : UInt32.MaxValue << (32 - prefixLength);
        return new IPAddress(new[]
        {
            (byte)(mask >> 24),
            (byte)(mask >> 16),
            (byte)(mask >> 8),
            (byte)mask
        });
    }


    public async ValueTask DisposeAsync()
    {
        this.StopListening();
        await this.client.DisposeAsync().ConfigureAwait(false);
    }
}
