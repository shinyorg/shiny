using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Shiny.AirPlay.Infrastructure;
using Shiny.AirPlay.Protocol.Dacp;
using Shiny.AirPlay.Protocol.Raop;
using Shiny.AirPlay.Protocol.Rtsp;
using Shiny.Net.Discovery;

namespace Shiny.AirPlay.Protocol.Receiver;


/// <summary>
/// An AirPlay 1 (RAOP) receiver: advertises <c>_raop._tcp</c>, answers RTSP (OPTIONS / ANNOUNCE / SETUP / RECORD /
/// SET_PARAMETER / FLUSH / TEARDOWN), and runs one <see cref="RaopStream"/> per sender.
/// </summary>
internal sealed class RaopReceiverServer : IAsyncDisposable
{
    /// <summary>Concurrent RTSP connections - one sender streams at a time, the rest are probes and a replacing sender.</summary>
    internal const int MaxConnections = 16;

    /// <summary>Body cap before a peer has authenticated, when a password is set (an SDP is a few hundred bytes).</summary>
    internal const int UnauthenticatedMaxBodyBytes = 64 * 1024;

    /// <summary>Body cap otherwise - artwork is the largest thing a sender posts.</summary>
    internal const int MaxBodyBytes = 4 * 1024 * 1024;

    /// <summary>How long a connection without a playing session may sit idle.</summary>
    internal static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(60);

    /// <summary>How long one request may take to arrive once it has started.</summary>
    internal static readonly TimeSpan MessageTimeout = TimeSpan.FromSeconds(30);

    readonly AirPlayReceiverOptions options;
    readonly IAirPlayPlatform platform;
    readonly IMdnsManager mdns;
    readonly ILogger logger;
    readonly CancellationTokenSource cts = new();
    readonly byte[] hardwareAddress;
    readonly object sessionLock = new();
    TcpListener? listener;
    IMdnsPublication? publication;
    IDisposable? backgroundWork;
    IncomingSession? current;


    public RaopReceiverServer(AirPlayReceiverOptions options, IAirPlayPlatform platform, IMdnsManager mdns, ILogger logger)
    {
        this.options = options;
        this.platform = platform;
        this.mdns = mdns;
        this.logger = logger;
        this.hardwareAddress = options.DeviceId != null
            ? RaopTransport.MacFromDeviceId(options.DeviceId)
            : DeriveHardwareAddress(options.Name);
        this.Name = options.Name;
    }


    public string Name { get; private set; }
    public int Port => this.listener == null ? 0 : ((IPEndPoint)this.listener.LocalEndpoint).Port;
    public IAirPlayIncomingSession? CurrentSession => this.current;
    public event EventHandler<IAirPlayIncomingSession>? SessionStarted;
    public event EventHandler<IAirPlayIncomingSession>? SessionEnded;
    internal string ServiceName => this.publication?.InstanceName ?? $"{Convert.ToHexString(this.hardwareAddress)}@{this.Name}";


    public async Task Start(CancellationToken ct)
    {
        this.listener = new TcpListener(IPAddress.IPv6Any, this.options.Port);
        this.listener.Server.DualMode = true;
        this.listener.Start();
        _ = new RtspAcceptor(this.listener, MaxConnections, this.HandleConnection, this.logger).Run(this.cts.Token);

        this.publication = await this.mdns.Publish(new MdnsServiceRegistration(
            $"{Convert.ToHexString(this.hardwareAddress)}@{this.options.Name}",
            "_raop._tcp",
            this.Port
        )
        {
            TxtRecords = new Dictionary<string, string>
            {
                ["txtvers"] = "1",
                ["ch"] = "2",
                ["cn"] = "0,1",
                ["et"] = "0,1",
                ["sv"] = "false",
                ["da"] = "true",
                ["sr"] = "44100",
                ["ss"] = "16",
                ["pw"] = this.options.Password != null ? "true" : "false",
                ["vn"] = "65537",
                ["tp"] = "UDP",
                ["md"] = "0,1,2",
                ["vs"] = "130.14",
                ["am"] = this.options.Model,
                ["sf"] = "0x4"
            }
        }, ct).ConfigureAwait(false);

        var at = this.publication.InstanceName.IndexOf('@');
        this.Name = at >= 0 ? this.publication.InstanceName[(at + 1)..] : this.publication.InstanceName;
        this.backgroundWork = this.platform.BeginBackgroundWork(AirPlayBackgroundWork.Receiving);
    }


    async Task HandleConnection(RtspConnection connection, CancellationToken ct)
    {
        var state = new ConnectionState(connection);
        state.Authenticated = this.options.Password == null;

        // a SETUP on another connection that takes this connection's session cancels Closing, which ends a Read
        // that is waiting with no idle timeout (a playing session is exempt from it)
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, state.Closing.Token);
        ct = linked.Token;
        try
        {
            while (!ct.IsCancellationRequested && !state.Closed)
            {
                // a sender may leave the connection quiet for as long as it streams; anything else gets the idle timeout
                connection.IdleTimeout = this.IsPlaying(state) ? null : IdleTimeout;
                connection.MessageTimeout = MessageTimeout;
                connection.MaxBodyBytes = state.Authenticated ? MaxBodyBytes : UnauthenticatedMaxBodyBytes;

                var request = await connection.Read(ct).ConfigureAwait(false);
                if (request == null)
                    break;

                var response = await this.Handle(state, request, ct).ConfigureAwait(false);
                await connection.Write(response, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            this.logger.LogDebug(ex, "AirPlay sender connection from {Remote} ended", connection.RemoteEndPoint);
        }
        finally
        {
            if (state.Session != null)
                this.EndSession(state.Session);

            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }


    sealed class ConnectionState(RtspConnection connection)
    {
        public RtspConnection Connection { get; } = connection;
        public string Nonce { get; } = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        public RaopSdp? Sdp { get; set; }
        public IncomingSession? Session { get; set; }
        public bool Closed { get; set; }
        public bool Authenticated { get; set; }

        /// <summary>Never disposed - another connection's SETUP may cancel it at any time.</summary>
        public CancellationTokenSource Closing { get; } = new();
    }


    bool IsPlaying(ConnectionState state)
    {
        lock (this.sessionLock)
            return state.Session != null && this.current == state.Session;
    }


    async Task<RtspMessage> Handle(ConnectionState state, RtspMessage request, CancellationToken ct)
    {
        var response = RtspMessage.Response(200, "OK");
        response.Headers["CSeq"] = request.Headers["CSeq"] ?? "0";
        response.Headers["Server"] = "AirTunes/130.14";
        response.Headers["Audio-Jack-Status"] = "connected; type=analog";

        var challenge = request.Headers["Apple-Challenge"];
        if (challenge != null)
        {
            var local = state.Connection.LocalEndPoint.Address;
            response.Headers["Apple-Response"] = AirPortKey.SignChallenge(RaopSdp.FromBase64(challenge), local.IsIPv4MappedToIPv6 ? local.MapToIPv4() : local, this.hardwareAddress);
        }

        if (this.options.Password != null && request.Method != "OPTIONS" && !this.IsAuthorized(state, request))
        {
            var denied = RtspMessage.Response(401, "Unauthorized");
            denied.Headers["CSeq"] = response.Headers["CSeq"]!;
            denied.Headers["Server"] = response.Headers["Server"]!;
            denied.Headers["WWW-Authenticate"] = $"Digest realm=\"raop\", nonce=\"{state.Nonce}\"";
            return denied;
        }
        if (this.options.Password != null && request.Method != "OPTIONS")
            state.Authenticated = true;

        switch (request.Method)
        {
            case "OPTIONS":
                response.Headers["Public"] = "ANNOUNCE, SETUP, RECORD, PAUSE, FLUSH, TEARDOWN, OPTIONS, GET_PARAMETER, SET_PARAMETER, POST, GET";
                break;

            case "ANNOUNCE":
                return this.Announce(state, request, response);

            case "SETUP":
                return this.Setup(state, request, response);

            case "RECORD":
                response.Headers["Audio-Latency"] = "11025";
                break;

            case "SET_PARAMETER":
                state.Session?.OnSetParameter(request);
                break;

            case "GET_PARAMETER":
                if (request.BodyText.Contains("volume", StringComparison.OrdinalIgnoreCase))
                    response.WithBody(Dmap.VolumeParameter(state.Session?.Volume ?? 1), "text/parameters");
                break;

            case "FLUSH":
                state.Session?.Flush(ParseRtpInfoSeq(request.Headers["RTP-Info"]));
                break;

            case "TEARDOWN":
                if (state.Session != null)
                    this.EndSession(state.Session);
                state.Session = null;
                response.Headers["Connection"] = "close";
                state.Closed = true;
                break;

            case "GET" when request.Uri.StartsWith("/info", StringComparison.Ordinal):
                response.WithBody(this.InfoPlist(), "application/x-apple-binary-plist");
                break;

            case "POST":
            case "GET":
                // /feedback and friends - acknowledging is enough
                break;

            default:
                response = RtspMessage.Response(501, "Not Implemented");
                response.Headers["CSeq"] = request.Headers["CSeq"] ?? "0";
                break;
        }

        await Task.CompletedTask.ConfigureAwait(false);
        return response;
    }


    RtspMessage Announce(ConnectionState state, RtspMessage request, RtspMessage response)
    {
        var sdp = RaopSdp.Parse(request.BodyText);
        try
        {
            sdp.ResolveFormat();
        }
        catch (Exception ex) when (ex is AirPlayNotSupportedException or InvalidDataException or FormatException)
        {
            this.logger.LogInformation("Rejecting a sender offering '{Codec}' - {Reason}", sdp.Codec, ex.Message);
            return Status(415, "Unsupported Media Type", request);
        }

        lock (this.sessionLock)
        {
            var busy = this.current != null && this.current.Connection != state.Connection;
            if (busy && this.options.WhenBusy == AirPlaySessionPolicy.Reject)
                return Status(453, "Not Enough Bandwidth", request);
        }

        state.Sdp = sdp;
        return response;
    }


    RtspMessage Setup(ConnectionState state, RtspMessage request, RtspMessage response)
    {
        if (state.Sdp == null)
            return Status(455, "Method Not Valid In This State", request);

        var transport = ParseTransport(request.Headers["Transport"]);
        var remote = state.Connection.RemoteEndPoint.Address;
        if (remote.IsIPv4MappedToIPv6)
            remote = remote.MapToIPv4();

        // a second SETUP on the same connection replaces that connection's own stream too
        var previous = state.Session;
        IncomingSession? replaced;
        IncomingSession session;
        lock (this.sessionLock)
        {
            replaced = this.current;
            var output = this.options.Playback == AirPlayPlaybackMode.Automatic ? this.platform.CreateAudioOutput() : null;
            RaopStream stream;
            try
            {
                stream = new RaopStream(
                    remote,
                    transport.TryGetValue("control_port", out var cp) ? cp : 0,
                    state.Sdp,
                    output,
                    this.options.BufferLatency,
                    this.logger
                );
            }
            catch (Exception ex)
            {
                output?.Dispose();
                this.logger.LogWarning(ex, "Could not set up the AirPlay stream");
                return Status(ex is AirPlayNotSupportedException or InvalidDataException or FormatException ? 415 : 500, "Stream Setup Failed", request);
            }
            session = new IncomingSession(
                state.Connection,
                state.Closing,
                stream,
                remote,
                request.Headers["X-Apple-Client-Name"] ?? request.Headers["User-Agent"],
                request.Headers["DACP-ID"],
                request.Headers["Active-Remote"],
                this.mdns,
                this.logger
            );
            this.current = session;
        }

        if (previous != null && previous != replaced)
            this.EndSession(previous);

        if (replaced != null)
        {
            this.EndSession(replaced);

            // the replaced sender's connection would otherwise sit in a read with no idle timeout, holding a slot
            if (replaced.Connection != state.Connection)
                replaced.CloseConnection();
        }

        state.Session = session;
        session.Stream.Start();

        response.Headers["Transport"] = $"RTP/AVP/UDP;unicast;mode=record;server_port={session.Stream.DataPort};control_port={session.Stream.ControlPort};timing_port={session.Stream.TimingPort}";
        response.Headers["Session"] = "1";
        this.logger.LogInformation("AirPlay sender {Sender} connected from {Address}", session.SenderName ?? "(unnamed)", remote);
        this.Raise(this.SessionStarted, session);
        return response;
    }


    void EndSession(IncomingSession session)
    {
        lock (this.sessionLock)
        {
            if (this.current == session)
                this.current = null;
        }

        if (session.End())
        {
            this.logger.LogInformation("AirPlay sender {Sender} disconnected", session.SenderName ?? "(unnamed)");
            this.Raise(this.SessionEnded, session);
        }
    }


    void Raise(EventHandler<IAirPlayIncomingSession>? handler, IAirPlayIncomingSession session)
    {
        try
        {
            handler?.Invoke(this, session);
        }
        catch (Exception ex)
        {
            this.logger.LogWarning(ex, "A session event handler threw");
        }
    }


    byte[] InfoPlist() => Plist.BinaryPlist.Write(new Dictionary<string, object>
    {
        ["deviceID"] = string.Join(':', this.hardwareAddress.Select(b => b.ToString("X2", CultureInfo.InvariantCulture))),
        ["name"] = this.Name,
        ["model"] = this.options.Model,
        ["sourceVersion"] = "130.14",
        ["statusFlags"] = 4L,
        ["features"] = 0L,
        ["pw"] = this.options.Password != null
    });


    bool IsAuthorized(ConnectionState state, RtspMessage request)
    {
        var header = request.Headers["Authorization"];
        if (header == null || !header.StartsWith("Digest", StringComparison.OrdinalIgnoreCase))
            return false;

        var values = header[6..].Split(',')
            .Select(x => x.Split('=', 2))
            .Where(x => x.Length == 2)
            .ToDictionary(x => x[0].Trim(), x => x[1].Trim().Trim('"'), StringComparer.OrdinalIgnoreCase);

        if (!values.TryGetValue("nonce", out var nonce) || nonce != state.Nonce)
            return false;

        var user = values.TryGetValue("username", out var u) ? u : "iTunes";
        var realm = values.TryGetValue("realm", out var r) ? r : "raop";
        var uri = values.TryGetValue("uri", out var x) ? x : request.Uri;
        var ha1 = RtspClient.Md5Hex($"{user}:{realm}:{this.options.Password}");
        var ha2 = RtspClient.Md5Hex($"{request.Method}:{uri}");
        var expected = RtspClient.Md5Hex($"{ha1}:{nonce}:{ha2}");
        return values.TryGetValue("response", out var given) && given.Equals(expected, StringComparison.OrdinalIgnoreCase);
    }


    static RtspMessage Status(int code, string reason, RtspMessage request)
    {
        var response = RtspMessage.Response(code, reason);
        response.Headers["CSeq"] = request.Headers["CSeq"] ?? "0";
        return response;
    }


    static ushort? ParseRtpInfoSeq(string? rtpInfo)
    {
        if (rtpInfo == null)
            return null;

        var seq = rtpInfo.Split(';').Select(x => x.Split('=', 2)).FirstOrDefault(x => x.Length == 2 && x[0].Trim() == "seq");
        return seq != null && ushort.TryParse(seq[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) ? s : null;
    }


    static Dictionary<string, int> ParseTransport(string? header)
    {
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in (header ?? "").Split(';').Select(x => x.Split('=', 2)).Where(x => x.Length == 2))
        {
            if (int.TryParse(kv[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var port))
                result[kv[0].Trim()] = port;
        }
        return result;
    }


    static byte[] DeriveHardwareAddress(string name)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes("shiny-airplay:" + name)).AsSpan(0, 6).ToArray();
        bytes[0] = (byte)((bytes[0] | 0x02) & 0xFE);
        return bytes;
    }


    public async ValueTask DisposeAsync()
    {
        this.cts.Cancel();
        this.listener?.Stop();

        IncomingSession? session;
        lock (this.sessionLock)
            session = this.current;

        if (session != null)
            this.EndSession(session);

        if (this.publication != null)
        {
            try
            {
                await this.publication.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                this.logger.LogDebug(ex, "Withdrawing the advertisement failed");
            }
        }

        this.backgroundWork?.Dispose();
        this.cts.Dispose();
    }


    /// <summary>One connected sender.</summary>
    internal sealed class IncomingSession : IAirPlayIncomingSession
    {
        readonly IMdnsManager mdns;
        readonly ILogger logger;
        readonly string? dacpId;
        readonly string? activeRemote;
        readonly CancellationTokenSource connectionClosing;
        int ended;


        public IncomingSession(
            RtspConnection connection,
            CancellationTokenSource connectionClosing,
            RaopStream stream,
            IPAddress senderAddress,
            string? senderName,
            string? dacpId,
            string? activeRemote,
            IMdnsManager mdns,
            ILogger logger
        )
        {
            this.Connection = connection;
            this.connectionClosing = connectionClosing;
            this.Stream = stream;
            this.SenderAddress = senderAddress;
            this.SenderName = senderName;
            this.dacpId = dacpId;
            this.activeRemote = activeRemote;
            this.mdns = mdns;
            this.logger = logger;
        }


        public RtspConnection Connection { get; }
        public RaopStream Stream { get; }
        public string? SenderName { get; }
        public IPAddress SenderAddress { get; }
        public AirPlayAudioFormat Format => this.Stream.Format;
        public double Volume => this.Stream.Volume;
        public AirPlayMetadata? Metadata { get; private set; }
        public AirPlayProgress? Progress { get; private set; }
        public bool CanSendCommands => this.dacpId != null && this.activeRemote != null;
        public event EventHandler<double>? VolumeChanged;
        public event EventHandler<AirPlayMetadata>? MetadataChanged;
        public event EventHandler<AirPlayProgress>? ProgressChanged;


        public IAsyncEnumerable<AirPlayAudioFrame> ReadAudio(CancellationToken ct = default) => this.Stream.ReadAudio(ct);


        public Task SendCommand(AirPlayRemoteCommand command, CancellationToken ct = default)
        {
            if (!this.CanSendCommands)
                throw new AirPlayNotSupportedException("The sender did not advertise a remote-control endpoint");

            return DacpServer.SendCommand(this.mdns, this.dacpId!, this.activeRemote!, command, ct);
        }


        // closing the connection ends the read loop, which ends the session and raises SessionEnded
        public async Task Disconnect(CancellationToken ct = default)
            => await this.Connection.DisposeAsync().ConfigureAwait(false);


        /// <summary>Ends the connection's read loop, which then disposes the connection.</summary>
        public void CloseConnection() => this.connectionClosing.Cancel();


        public void Flush(ushort? untilSeq) => this.Stream.Flush(untilSeq);


        public void OnSetParameter(RtspMessage request)
        {
            var contentType = request.ContentType ?? "";
            if (contentType.StartsWith("text/parameters", StringComparison.OrdinalIgnoreCase))
            {
                var parameters = Dmap.ParseParameters(request.BodyText);
                if (parameters.TryGetValue("volume", out var vol) && double.TryParse(vol, NumberStyles.Float, CultureInfo.InvariantCulture, out var db))
                {
                    var volume = Dmap.FromDecibels(db);
                    this.Stream.SetVolume(volume);
                    this.Invoke(this.VolumeChanged, volume);
                }
                if (parameters.TryGetValue("progress", out var progress))
                {
                    var parsed = ParseProgress(progress, this.Format.SampleRate);
                    if (parsed != null)
                    {
                        this.Progress = parsed;
                        this.Invoke(this.ProgressChanged, parsed);
                    }
                }
            }
            else if (contentType.StartsWith("application/x-dmap-tagged", StringComparison.OrdinalIgnoreCase))
            {
                var metadata = Dmap.ToMetadata(Dmap.Decode(request.Body), this.Metadata);
                if (metadata != null)
                {
                    this.Metadata = metadata;
                    this.Invoke(this.MetadataChanged, metadata);
                }
            }
            else if (contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) && request.Body.Length > 0)
            {
                var metadata = (this.Metadata ?? new AirPlayMetadata()) with { Artwork = request.Body, ArtworkMimeType = contentType };
                this.Metadata = metadata;
                this.Invoke(this.MetadataChanged, metadata);
            }
        }


        internal static AirPlayProgress? ParseProgress(string value, int sampleRate)
        {
            var parts = value.Split('/');
            if (parts.Length != 3 ||
                !uint.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var start) ||
                !uint.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var current) ||
                !uint.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var end))
                return null;

            var position = TimeSpan.FromSeconds(Math.Max(0, unchecked((int)(current - start))) / (double)sampleRate);
            var duration = TimeSpan.FromSeconds(Math.Max(0, unchecked((int)(end - start))) / (double)sampleRate);
            return new AirPlayProgress(position, duration);
        }


        void Invoke<T>(EventHandler<T>? handler, T value)
        {
            try
            {
                handler?.Invoke(this, value);
            }
            catch (Exception ex)
            {
                this.logger.LogWarning(ex, "A session event handler threw");
            }
        }


        /// <summary>Returns true the first time - the caller raises SessionEnded.</summary>
        public bool End()
        {
            if (Interlocked.Exchange(ref this.ended, 1) == 1)
                return false;

            this.Stream.Dispose();
            return true;
        }
    }
}
