using System.Net;
using System.Text;
using Microsoft.Extensions.Logging;
using Shiny.Net.Wifi.NetworkManager;
using Tmds.DBus.Protocol;

namespace Shiny.Net.Wifi;


/// <summary>
/// Linux access point hosting through NetworkManager's AP mode, with NAT and DHCP supplied by
/// NetworkManager's <c>shared</c> IPv4 method.
/// </summary>
/// <remarks>
/// <para>Unlike Android's local-only hotspot this is a full access point: the SSID, passphrase and
/// band are yours to choose, and clients are routed out through whatever other connection the
/// machine has. It needs a Wi-Fi adapter whose driver supports AP mode - most do, a few cheap USB
/// dongles do not, and those fail at activation rather than up front.</para>
/// <para>Bringing the access point up takes the Wi-Fi radio out of station mode, so the machine
/// drops off any network it was joined to unless the adapter supports concurrent station/AP.</para>
/// </remarks>
public class LinuxWifiHotspot(ILogger<LinuxWifiHotspot> logger) : AbstractWifiHotspot
{
    const string DefaultSsid = "shiny-hotspot";

    readonly NmClient client = new();

    public override bool IsSupported => true;

    /// <summary>How long the access point may take to come up after NetworkManager accepted it.</summary>
    internal TimeSpan ActivationTimeout { get; set; } = TimeSpan.FromSeconds(30);

    static readonly TimeSpan activationPollInterval = TimeSpan.FromMilliseconds(250);


    protected override async Task<IHotspotSession> StartNative(HotspotConfiguration? config, CancellationToken ct)
    {
        var device = await this.client.GetWifiDevicePath(ct).ConfigureAwait(false);
        var interfaceName = await this.client.GetInterfaceName(device, ct).ConfigureAwait(false);

        var ssid = config?.Ssid ?? DefaultSsid;
        var passphrase = config?.Passphrase;
        var settings = BuildApSettings(ssid, passphrase, config?.Band ?? WifiBand.Unknown, config?.IsHidden ?? false);

        string activePath;
        try
        {
            activePath = await this.client
                .AddAndActivate(settings, device, NmConstants.NullPath, @volatile: true, ct)
                .ConfigureAwait(false);
        }
        catch (DBusExceptionBase ex)
        {
            throw new WifiException($"NetworkManager could not raise the access point - {ex.Describe()}. The adapter may not support AP mode, or the polkit action org.freedesktop.NetworkManager.network-control may be denied", ex);
        }

        // the reply only means NetworkManager accepted the request - an adapter without AP mode, a driver
        // failure or polkit fails afterwards, and the shared IPv4 address only exists once it is up
        await this.WaitForActivation(activePath, ct).ConfigureAwait(false);

        var ip = await this.client.GetIp4Config(device, ct).ConfigureAwait(false);
        var info = new HotspotInfo
        {
            Ssid = ssid,
            Passphrase = passphrase,
            Security = passphrase == null ? WifiSecurity.Open : WifiSecurity.Wpa2Psk,
            Band = config?.Band ?? WifiBand.Unknown,
            Address = ip?.Addresses.FirstOrDefault()
        };

        logger.HotspotStarted(ssid);
        var session = new LinuxHotspotSession(this.client, activePath, interfaceName, info, this.OnSessionEnded, logger);
        session.StartMonitoring();
        return session;
    }


    async Task WaitForActivation(string activePath, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(this.ActivationTimeout);
        try
        {
            var outcome = ActivationOutcome.Pending;
            while (outcome == ActivationOutcome.Pending)
            {
                var state = await this.client.GetActiveConnectionState(activePath, timeout.Token).ConfigureAwait(false);
                outcome = Classify(state);

                if (outcome == ActivationOutcome.Pending)
                    await Task.Delay(activationPollInterval, timeout.Token).ConfigureAwait(false);
            }

            if (outcome == ActivationOutcome.Down)
                throw new WifiException("NetworkManager could not bring the access point up. The adapter may not support AP mode, or the polkit action org.freedesktop.NetworkManager.network-control may be denied");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            await this.TryDeactivate(activePath).ConfigureAwait(false);
            throw new WifiException($"The access point did not come up within {this.ActivationTimeout.TotalSeconds:0} seconds. The adapter may not support AP mode");
        }
        catch (OperationCanceledException)
        {
            await this.TryDeactivate(activePath).ConfigureAwait(false);
            throw;
        }
        catch (DBusExceptionBase ex)
        {
            await this.TryDeactivate(activePath).ConfigureAwait(false);
            throw new WifiException($"Lost track of the access point while it came up - {ex.Describe()}", ex);
        }
    }


    async Task TryDeactivate(string activePath)
    {
        try
        {
            await this.client.Deactivate(activePath, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // most likely already gone - nothing more to clean up
            logger.WifiError(ex, "Could not take down an access point that failed to come up");
        }
    }


    /// <summary>What an active connection's state (null once NetworkManager removed it) says about the access point.</summary>
    internal static ActivationOutcome Classify(uint? activeConnectionState) => activeConnectionState switch
    {
        NmConstants.ActiveConnectionActivated => ActivationOutcome.Up,
        null or NmConstants.ActiveConnectionDeactivating or NmConstants.ActiveConnectionDeactivated => ActivationOutcome.Down,
        _ => ActivationOutcome.Pending
    };


    static NmConnectionSettings BuildApSettings(string ssid, string? passphrase, WifiBand band, bool hidden)
    {
        var settings = new NmConnectionSettings();

        var connection = settings.Group("connection");
        connection["id"] = VariantValue.String(ssid);
        connection["type"] = VariantValue.String("802-11-wireless");
        connection["autoconnect"] = VariantValue.Bool(false);

        var wireless = settings.Group("802-11-wireless");
        wireless["ssid"] = VariantValue.Array(Encoding.UTF8.GetBytes(ssid));
        wireless["mode"] = VariantValue.String("ap");
        wireless["hidden"] = VariantValue.Bool(hidden);

        // NetworkManager names the bands "bg" and "a" after the 802.11 amendments; it has no 6 GHz
        // AP band, so a 6 GHz request falls through to letting the driver choose
        var bandName = band switch
        {
            WifiBand.TwoPointFourGhz => "bg",
            WifiBand.FiveGhz => "a",
            _ => null
        };
        if (bandName != null)
            wireless["band"] = VariantValue.String(bandName);

        if (passphrase != null)
        {
            var security = settings.Group("802-11-wireless-security");
            security["key-mgmt"] = VariantValue.String("wpa-psk");
            security["psk"] = VariantValue.String(passphrase);
        }

        // "shared" is what turns this into a usable hotspot rather than an isolated AP - it starts
        // a DHCP server on the interface and NATs clients out through the machine's other route
        settings.Group("ipv4")["method"] = VariantValue.String("shared");
        settings.Group("ipv6")["method"] = VariantValue.String("ignore");

        return settings;
    }
}


enum ActivationOutcome
{
    Pending,
    Up,
    Down
}


class LinuxHotspotSession(
    NmClient client,
    string activeConnectionPath,
    string interfaceName,
    HotspotInfo info,
    Action<IHotspotSession> onEnded,
    ILogger logger
) : IHotspotSession
{
    static readonly TimeSpan coalesceDelay = TimeSpan.FromMilliseconds(250);
    static readonly TimeSpan resubscribeDelay = TimeSpan.FromSeconds(1);
    static readonly TimeSpan maxResubscribeDelay = TimeSpan.FromSeconds(30);

    readonly CancellationTokenSource monitorCancel = new();
    int stopped;
    int checkScheduled;

    public HotspotInfo Info => info;
    public bool IsRunning => Volatile.Read(ref this.stopped) == 0;


    /// <summary>
    /// Watches NetworkManager so a session whose access point went down on its own (the radio was
    /// switched off, another connection took the device, the driver dropped AP mode) ends rather
    /// than claiming to run.
    /// </summary>
    internal void StartMonitoring() => _ = this.Monitor(this.monitorCancel.Token);


    async Task Monitor(CancellationToken ct)
    {
        var delay = resubscribeDelay;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                NmWatch? watch = null;
                try
                {
                    watch = await client.Watch(this.OnSignal, ct).ConfigureAwait(false);
                    delay = resubscribeDelay;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.WifiError(ex, "Could not watch the hotspot's NetworkManager connection - retrying");
                }

                // a change may have gone unheard while nothing was watching
                await this.CheckStillUp().ConfigureAwait(false);

                if (watch != null)
                {
                    using (watch)
                        await Task.WhenAny(watch.Lost, Task.Delay(Timeout.Infinite, ct)).ConfigureAwait(false);
                }

                await Task.Delay(delay, ct).ConfigureAwait(false);
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, maxResubscribeDelay.Ticks));
            }
        }
        catch (OperationCanceledException)
        {
            // stopped
        }
    }


    void OnSignal()
    {
        if (Interlocked.Exchange(ref this.checkScheduled, 1) == 0)
            _ = this.CheckAfterDelay();
    }


    async Task CheckAfterDelay()
    {
        await Task.Delay(coalesceDelay).ConfigureAwait(false);
        Volatile.Write(ref this.checkScheduled, 0);
        await this.CheckStillUp().ConfigureAwait(false);
    }


    async Task CheckStillUp()
    {
        if (!this.IsRunning)
            return;

        try
        {
            var state = await client.GetActiveConnectionState(activeConnectionPath).ConfigureAwait(false);
            if (LinuxWifiHotspot.Classify(state) == ActivationOutcome.Down)
                this.End();
        }
        catch (Exception ex)
        {
            // the bus is unavailable - the monitor resubscribes and checks again
            logger.WifiError(ex, "Could not read the hotspot's NetworkManager connection state");
        }
    }


    void End()
    {
        // two overlapping ends (Stop, the monitor) - end it once
        if (Interlocked.Exchange(ref this.stopped, 1) == 0)
        {
            this.monitorCancel.Cancel();
            logger.HotspotStopped();
            onEnded(this);
        }
    }


    /// <remarks>
    /// NetworkManager does not expose the stations associated with an AP-mode device, so this reads
    /// the kernel's neighbour table instead and keeps the entries on the hotspot interface. A client
    /// appears once it has taken a DHCP lease and talked to the gateway, not the moment it
    /// associates, and stale entries linger for a minute or so after one leaves.
    /// </remarks>
    public Task<IReadOnlyList<HotspotClient>> GetClients(CancellationToken ct = default)
    {
        var clients = ArpTable
            .Read(interfaceName)
            .Select(x => new HotspotClient { MacAddress = x.MacAddress, IpAddress = x.Address })
            .ToArray();

        return Task.FromResult<IReadOnlyList<HotspotClient>>(clients);
    }


    public async Task Stop(CancellationToken ct = default)
    {
        if (!this.IsRunning)
            return;

        try
        {
            await client.Deactivate(activeConnectionPath, ct).ConfigureAwait(false);
        }
        catch (DBusErrorReplyException ex) when (LinuxWifiManager.IsAlreadyGone(ex))
        {
            // the access point already went down (the radio was switched off, another connection
            // took the device, NetworkManager restarted) - stopped is what the caller wanted
        }
        catch (DBusExceptionBase ex)
        {
            // still up, so the session stays running and Stop can be called again
            throw new WifiException($"NetworkManager could not take the access point down - {ex.Describe()}. The polkit action org.freedesktop.NetworkManager.network-control may be denied", ex);
        }

        // two overlapping Stops both get here (the second finds it already gone) - end it once
        this.End();
    }


    public async ValueTask DisposeAsync()
    {
        try
        {
            await this.Stop().ConfigureAwait(false);
        }
        catch (WifiException ex)
        {
            // dispose must not throw - the access point is left to NetworkManager
            logger.WifiError(ex, "Could not stop the hotspot while disposing it");
        }
    }
}
