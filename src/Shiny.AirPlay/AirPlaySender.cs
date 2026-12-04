using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Shiny.AirPlay.Infrastructure;
using Shiny.AirPlay.Protocol;
using Shiny.AirPlay.Protocol.AirPlay2;
using Shiny.AirPlay.Protocol.Dacp;
using Shiny.AirPlay.Protocol.Hap;
using Shiny.AirPlay.Protocol.Raop;
using Shiny.AirPlay.Protocol.Rtsp;
using Shiny.Net.Discovery;

namespace Shiny.AirPlay;


internal sealed class AirPlaySender : IAirPlaySender, IAsyncDisposable
{
    readonly IAirPlayPlatform platform;
    readonly IMdnsManager mdns;
    readonly IAirPlayCredentialStore credentials;
    readonly ILoggerFactory loggerFactory;
    readonly ILogger logger;
    readonly SemaphoreSlim dacpLock = new(1, 1);
    readonly object sessionsLock = new();
    readonly List<AirPlayAudioSession> sessions = new();
    DacpServer? dacp;


    public AirPlaySender(
        IAirPlayPlatform platform,
        IMdnsManager mdns,
        IAirPlayCredentialStore credentials,
        ILoggerFactory loggerFactory
    )
    {
        this.platform = platform;
        this.mdns = mdns;
        this.credentials = credentials;
        this.loggerFactory = loggerFactory;
        this.logger = loggerFactory.CreateLogger<AirPlaySender>();
    }


    public AirPlaySenderCapabilities Capabilities => this.platform.SenderCapabilities;
    public bool IsSystemRouteAirPlay => this.platform.IsSystemRouteAirPlay;

    public IReadOnlyList<IAirPlayAudioSession> Sessions
    {
        get
        {
            lock (this.sessionsLock)
                return this.sessions.ToArray();
        }
    }


    public Task<AccessState> RequestAccess(bool systemAudio = false, CancellationToken ct = default)
        => this.platform.RequestSenderAccess(systemAudio, ct);


    public Task ShowSystemRoutePicker(CancellationToken ct = default)
    {
        if (!this.Capabilities.HasFlag(AirPlaySenderCapabilities.SystemRoutePicker))
            throw new AirPlayNotSupportedException("The system AirPlay picker only exists on iOS, Mac Catalyst and macOS");

        return this.platform.ShowSystemRoutePicker(ct);
    }


    public async IAsyncEnumerable<AirPlayDeviceChange> Discover([EnumeratorCancellation] CancellationToken ct = default)
    {
        var channel = Channel.CreateUnbounded<MdnsBrowseResult>(new UnboundedChannelOptions { SingleReader = true });
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        async Task Browse(string type)
        {
            try
            {
                await foreach (var result in this.mdns.Browse(new MdnsBrowseConfig(type), cts.Token).ConfigureAwait(false))
                    await channel.Writer.WriteAsync(result, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                this.logger.LogWarning(ex, "Browsing {Type} failed", type);
            }
        }

        var browsers = Task.WhenAll(Browse(AirPlayDeviceParser.RaopService), Browse(AirPlayDeviceParser.AirPlayService))
            .ContinueWith(_ => channel.Writer.TryComplete(), TaskScheduler.Default);

        var parser = new AirPlayDeviceParser();
        try
        {
            await foreach (var result in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                var change = parser.Apply(result);
                if (change != null)
                    yield return change;
            }
        }
        finally
        {
            cts.Cancel();
            await browsers.ConfigureAwait(false);
        }
    }


    public async Task<IAirPlayAudioSession> Connect(AirPlayDevice device, AirPlayConnectOptions? options = null, CancellationToken ct = default)
    {
        options ??= new AirPlayConnectOptions();
        if (!device.SupportsAudio && options.Protocol == null)
            throw new AirPlayNotSupportedException($"'{device.Name}' does not accept an audio stream this library can send (it needs FairPlay or MFi authentication)");

        var protocol = options.Protocol ?? AirPlayDeviceParser.PreferredProtocol(device);
        var endPoint = EndPointFor(device, protocol);
        var dacp = await this.GetDacp(ct).ConfigureAwait(false);
        var activeRemote = dacp.NewActiveRemote();

        AirPlayControllerIdentity? identity = null;
        AirPlayPairingCredentials? stored = null;
        if (protocol == AirPlayProtocol.AirPlay2)
        {
            identity = await this.credentials.GetOrCreateIdentity(ct).ConfigureAwait(false);
            stored = await this.credentials.Get(device.Id, ct).ConfigureAwait(false);
        }

        var context = new AirPlayTransportContext(
            dacp.DacpId,
            activeRemote,
            options.SenderName ?? this.platform.DeviceName,
            SenderDeviceId(identity, dacp.DacpId),
            identity,
            stored
        );

        var transportLogger = this.loggerFactory.CreateLogger("Shiny.AirPlay.Transport");
        this.logger.LogInformation("Connecting to '{Device}' at {EndPoint} over {Protocol}", device.Name, endPoint, protocol);
        IAirPlayTransport transport = protocol == AirPlayProtocol.AirPlay2
            ? await AirPlay2Transport.Connect(endPoint, device, options, context, transportLogger, ct).ConfigureAwait(false)
            : await RaopTransport.Connect(endPoint, device, options, context, transportLogger, ct).ConfigureAwait(false);

        var session = new AirPlayAudioSession(
            device,
            transport,
            this.platform,
            options.Volume,
            this.loggerFactory.CreateLogger<AirPlayAudioSession>(),
            this.OnSessionClosed
        );
        dacp.Register(activeRemote, session.RaiseRemoteCommand);

        lock (this.sessionsLock)
            this.sessions.Add(session);

        return session;
    }


    public async Task Pair(AirPlayDevice device, Func<CancellationToken, Task<string?>> pinProvider, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pinProvider);
        var identity = await this.credentials.GetOrCreateIdentity(ct).ConfigureAwait(false);
        var endPoint = EndPointFor(device, AirPlayProtocol.AirPlay2);

        var connection = await RtspConnection.Connect(endPoint, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        await using var rtsp = new RtspClient(connection, this.loggerFactory.CreateLogger("Shiny.AirPlay.Pairing"));
        rtsp.DefaultHeaders["User-Agent"] = "AirPlay/550.10";

        var paired = await HapPairing.PinSetup(rtsp, device.Id, identity, pinProvider, ct).ConfigureAwait(false);
        await this.credentials.Set(paired, ct).ConfigureAwait(false);
        this.logger.LogInformation("Paired with '{Device}'", device.Name);
    }


    public Task Unpair(AirPlayDevice device, CancellationToken ct = default) => this.credentials.Remove(device.Id, ct);


    public async Task<bool> IsPaired(AirPlayDevice device, CancellationToken ct = default)
        => await this.credentials.Get(device.Id, ct).ConfigureAwait(false) != null;


    async Task<DacpServer> GetDacp(CancellationToken ct)
    {
        if (this.dacp != null)
            return this.dacp;

        await this.dacpLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            this.dacp ??= await DacpServer.Start(this.mdns, this.loggerFactory.CreateLogger<DacpServer>(), ct).ConfigureAwait(false);
            return this.dacp;
        }
        finally
        {
            this.dacpLock.Release();
        }
    }


    void OnSessionClosed(AirPlayAudioSession session)
    {
        this.dacp?.Unregister(session.ActiveRemote);
        lock (this.sessionsLock)
            this.sessions.Remove(session);
    }


    internal static IPEndPoint EndPointFor(AirPlayDevice device, AirPlayProtocol protocol)
    {
        var port = protocol == AirPlayProtocol.AirPlay2
            ? (device.AirPlayPort > 0 ? device.AirPlayPort : device.RaopPort)
            : (device.RaopPort > 0 ? device.RaopPort : device.AirPlayPort);

        if (port <= 0)
            throw new AirPlayException($"'{device.Name}' has not advertised a port yet");

        var address = device.Addresses.FirstOrDefault(x => x.AddressFamily == AddressFamily.InterNetwork)
            ?? device.Addresses.FirstOrDefault()
            ?? throw new AirPlayException($"'{device.Name}' has no address yet");

        return new IPEndPoint(address, port);
    }


    /// <summary>A MAC-style id that stays the same for this app install, as AirPlay 2 receivers expect.</summary>
    static string SenderDeviceId(AirPlayControllerIdentity? identity, string fallback)
    {
        var seed = identity?.PublicKey ?? Convert.FromHexString(fallback);
        var bytes = System.Security.Cryptography.SHA256.HashData(seed).AsSpan(0, 6).ToArray();
        bytes[0] = (byte)((bytes[0] | 0x02) & 0xFE);   // locally administered, unicast
        return string.Join(':', bytes.Select(b => b.ToString("X2", System.Globalization.CultureInfo.InvariantCulture)));
    }


    public async ValueTask DisposeAsync()
    {
        foreach (var session in this.Sessions.ToArray())
            await session.DisposeAsync().ConfigureAwait(false);

        if (this.dacp != null)
            await this.dacp.DisposeAsync().ConfigureAwait(false);

        this.dacpLock.Dispose();
    }
}
