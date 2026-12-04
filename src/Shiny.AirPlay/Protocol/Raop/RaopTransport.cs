using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Shiny.AirPlay.Protocol.Rtp;
using Shiny.AirPlay.Protocol.Rtsp;

namespace Shiny.AirPlay.Protocol.Raop;


/// <summary>
/// AirPlay 1 audio (RAOP): OPTIONS / ANNOUNCE (SDP) / SETUP / RECORD over plain RTSP, ALAC over RTP, AES-128-CBC
/// with an RSA-wrapped key when the receiver asks for it (et=1), unencrypted when it allows (et=0).
/// </summary>
internal sealed class RaopTransport : IAirPlayTransport
{
    readonly RtspClient rtsp;
    readonly RtpAudioSender rtp;
    readonly ILogger logger;
    readonly string uri;
    readonly CancellationTokenSource lifetime = new();
    string? session;
    int disposed;


    RaopTransport(RtspClient rtsp, RtpAudioSender rtp, string uri, string activeRemote, ILogger logger)
    {
        this.rtsp = rtsp;
        this.rtp = rtp;
        this.uri = uri;
        this.ActiveRemote = activeRemote;
        this.logger = logger;
    }


    public AirPlayProtocol Protocol => AirPlayProtocol.Raop;
    public TimeSpan Latency { get; private set; } = TimeSpan.FromSeconds(2);
    public string ActiveRemote { get; }
    public event EventHandler<Exception?>? Closed;


    public static async Task<RaopTransport> Connect(
        IPEndPoint endPoint,
        AirPlayDevice device,
        AirPlayConnectOptions options,
        AirPlayTransportContext context,
        ILogger logger,
        CancellationToken ct
    )
    {
        var connection = await RtspConnection.Connect(endPoint, options.ConnectTimeout, ct).ConfigureAwait(false);
        var rtsp = new RtspClient(connection, logger) { Password = options.Password };
        var rtp = new RtpAudioSender(endPoint.AddressFamily, logger);
        var local = connection.LocalEndPoint.Address.IsIPv4MappedToIPv6
            ? connection.LocalEndPoint.Address.MapToIPv4()
            : connection.LocalEndPoint.Address;
        var sessionId = ((uint)Random.Shared.Next()).ToString(CultureInfo.InvariantCulture);
        var transport = new RaopTransport(rtsp, rtp, $"rtsp://{FormatHost(local)}/{sessionId}", context.ActiveRemote, logger);

        try
        {
            rtsp.DefaultHeaders["User-Agent"] = "AirPlay/381.13";
            rtsp.DefaultHeaders["Client-Instance"] = context.DacpId;
            rtsp.DefaultHeaders["DACP-ID"] = context.DacpId;
            rtsp.DefaultHeaders["Active-Remote"] = context.ActiveRemote;

            await transport.Setup(device, endPoint.Address, local, sessionId, options, ct).ConfigureAwait(false);
            return transport;
        }
        catch
        {
            await transport.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }


    async Task Setup(AirPlayDevice device, IPAddress remote, IPAddress local, string sessionId, AirPlayConnectOptions options, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(options.ConnectTimeout);
        var token = timeout.Token;

        // Apple-Challenge proves the receiver holds the AirPort key; some receivers insist on seeing one
        var challenge = RandomNumberGenerator.GetBytes(16);
        var options1 = RtspMessage.Request("OPTIONS", "*");
        options1.Headers["Apple-Challenge"] = Convert.ToBase64String(challenge).TrimEnd('=');
        var optionsResponse = await this.rtsp.Send(options1, token).ConfigureAwait(false);
        var appleResponse = optionsResponse.Headers["Apple-Response"];
        if (appleResponse != null && !AirPortKey.VerifyChallengeResponse(challenge, remote, MacFromDeviceId(device.Id), appleResponse))
            this.logger.LogDebug("Apple-Response from {Device} did not verify - continuing anyway", device.Name);

        var encryption = ChooseEncryption(device);
        var sdp = new StringBuilder()
            .Append("v=0\r\n")
            .Append(CultureInfo.InvariantCulture, $"o=iTunes {sessionId} 0 IN {AddressType(local)} {FormatSdpAddress(local)}\r\n")
            .Append("s=iTunes\r\n")
            .Append(CultureInfo.InvariantCulture, $"c=IN {AddressType(remote)} {FormatSdpAddress(remote)}\r\n")
            .Append("t=0 0\r\n")
            .Append("m=audio 0 RTP/AVP 96\r\n")
            .Append("a=rtpmap:96 AppleLossless\r\n")
            .Append("a=fmtp:96 352 0 16 40 10 14 2 255 0 0 44100\r\n");

        if (encryption == RaopEncryption.Rsa)
        {
            var key = RandomNumberGenerator.GetBytes(16);
            var iv = RandomNumberGenerator.GetBytes(16);
            sdp.Append("a=rsaaeskey:").Append(Convert.ToBase64String(AirPortKey.EncryptAesKey(key)).TrimEnd('=')).Append("\r\n");
            sdp.Append("a=aesiv:").Append(Convert.ToBase64String(iv).TrimEnd('=')).Append("\r\n");
            this.rtp.SetPacketBuilder(AesPacketBuilder(key, iv));
        }

        await this.rtsp.Send(RtspMessage.Request("ANNOUNCE", this.uri).WithBody(sdp.ToString(), "application/sdp"), token).ConfigureAwait(false);

        var setup = RtspMessage.Request("SETUP", this.uri);
        setup.Headers["Transport"] = $"RTP/AVP/UDP;unicast;interleaved=0-1;mode=record;control_port={this.rtp.LocalControlPort};timing_port={this.rtp.LocalTimingPort}";
        var setupResponse = await this.rtsp.Send(setup, token).ConfigureAwait(false);

        this.session = setupResponse.Headers["Session"]?.Split(';')[0].Trim() ?? "1";
        this.rtsp.DefaultHeaders["Session"] = this.session;

        var transport = ParseTransport(setupResponse.Headers["Transport"]);
        if (!transport.TryGetValue("server_port", out var serverPort))
            throw new AirPlayException($"'{device.Name}' did not return a server port in SETUP");

        var controlPort = transport.TryGetValue("control_port", out var cp) ? cp : serverPort + 1;
        this.rtp.SetRemote(remote, serverPort, controlPort);

        var record = RtspMessage.Request("RECORD", this.uri);
        record.Headers["Range"] = "npt=0-";
        record.Headers["RTP-Info"] = $"seq={this.rtp.NextSequence};rtptime={this.rtp.NextTimestamp}";
        var recordResponse = await this.rtsp.Send(record, token).ConfigureAwait(false);

        if (int.TryParse(recordResponse.Headers["Audio-Latency"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var receiverLatency) && receiverLatency > 0)
            this.logger.LogDebug("'{Device}' reports {Latency} frames of its own latency", device.Name, receiverLatency);

        this.Latency = TimeSpan.FromSeconds((this.rtp.LatencyFrames + Math.Max(receiverLatency, 0)) / (double)RtpAudioSender.SampleRate);
        this.rtp.MarkDiscontinuity();

        if (options.Volume is double volume)
            await this.SetVolume(volume, token).ConfigureAwait(false);

        _ = this.KeepAlive(this.lifetime.Token);
    }


    public void SendAudio(ReadOnlySpan<byte> pcm) => this.rtp.Send(pcm);


    public Task SetVolume(double volume, CancellationToken ct)
        => this.rtsp.Send(RtspMessage.Request("SET_PARAMETER", this.uri).WithBody(Dmap.VolumeParameter(volume), "text/parameters"), ct);


    public async Task SetMetadata(AirPlayMetadata metadata, CancellationToken ct)
    {
        var rtpTime = this.rtp.NextTimestamp.ToString(CultureInfo.InvariantCulture);
        if (metadata.Title != null || metadata.Artist != null || metadata.Album != null)
        {
            var request = RtspMessage.Request("SET_PARAMETER", this.uri).WithBody(Dmap.EncodeTrack(metadata), "application/x-dmap-tagged");
            request.Headers["RTP-Info"] = $"rtptime={rtpTime}";
            await this.rtsp.Send(request, ct).ConfigureAwait(false);
        }

        if (metadata.Artwork is ReadOnlyMemory<byte> artwork && artwork.Length > 0)
        {
            var request = RtspMessage.Request("SET_PARAMETER", this.uri).WithBody(artwork.ToArray(), metadata.ArtworkMimeType ?? "image/jpeg");
            request.Headers["RTP-Info"] = $"rtptime={rtpTime}";
            await this.rtsp.Send(request, ct).ConfigureAwait(false);
        }
    }


    public Task SetProgress(TimeSpan position, TimeSpan duration, CancellationToken ct)
        => this.rtsp.Send(RtspMessage.Request("SET_PARAMETER", this.uri).WithBody(ProgressParameter(this.rtp, position, duration), "text/parameters"), ct);


    public async Task Flush(CancellationToken ct)
    {
        var flush = RtspMessage.Request("FLUSH", this.uri);
        flush.Headers["RTP-Info"] = $"seq={this.rtp.NextSequence};rtptime={this.rtp.NextTimestamp}";
        await this.rtsp.Send(flush, ct).ConfigureAwait(false);
        this.rtp.MarkDiscontinuity();
    }


    async Task KeepAlive(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
                await this.rtsp.Send(RtspMessage.Request("OPTIONS", "*"), ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            this.logger.LogInformation(ex, "RAOP keep-alive failed - the device dropped the session");
            this.Closed?.Invoke(this, ex);
        }
    }


    internal static string ProgressParameter(RtpAudioSender rtp, TimeSpan position, TimeSpan duration)
    {
        var current = unchecked(rtp.NextTimestamp - rtp.LatencyFrames);
        var start = unchecked(current - (uint)(position.TotalSeconds * RtpAudioSender.SampleRate));
        var end = unchecked(start + (uint)(duration.TotalSeconds * RtpAudioSender.SampleRate));
        return string.Create(CultureInfo.InvariantCulture, $"progress: {start}/{current}/{end}\r\n");
    }


    static RtpPacketBuilder AesPacketBuilder(byte[] key, byte[] iv)
    {
        var aes = Aes.Create();
        aes.Key = key;
        return (header, frame, packet) =>
        {
            header.CopyTo(packet);
            var encryptedLength = frame.Length / 16 * 16;
            if (encryptedLength > 0)
                aes.EncryptCbc(frame[..encryptedLength], iv, packet.Slice(header.Length, encryptedLength), PaddingMode.None);

            frame[encryptedLength..].CopyTo(packet[(header.Length + encryptedLength)..]);
            return header.Length + frame.Length;
        };
    }


    internal static RaopEncryption ChooseEncryption(AirPlayDevice device)
    {
        var raop = device.TxtRecords.TryGetValue(AirPlayDeviceParser.RaopService, out var txt) ? txt : null;
        var et = raop != null && raop.TryGetValue("et", out var value) ? value : "0";
        var types = et.Split(',').Select(x => x.Trim()).ToArray();
        if (types.Contains("0"))
            return RaopEncryption.None;

        if (types.Contains("1"))
            return RaopEncryption.Rsa;

        throw new AirPlayNotSupportedException($"'{device.Name}' only accepts FairPlay / MFi encrypted AirPlay 1 audio (et={et}), which needs Apple's licensed keys");
    }


    static Dictionary<string, int> ParseTransport(string? header)
    {
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (header == null)
            return result;

        foreach (var kv in header.Split(';').Select(x => x.Split('=', 2)).Where(x => x.Length == 2))
        {
            if (int.TryParse(kv[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var port))
                result[kv[0].Trim()] = port;
        }
        return result;
    }


    internal static byte[] MacFromDeviceId(string id)
    {
        var hex = id.Replace(":", "", StringComparison.Ordinal);
        return hex.Length == 12 && hex.All(Uri.IsHexDigit) ? Convert.FromHexString(hex) : new byte[6];
    }


    static string AddressType(IPAddress address) => address.AddressFamily == AddressFamily.InterNetworkV6 ? "IP6" : "IP4";
    static string FormatSdpAddress(IPAddress address) => address.ToString().Split('%')[0];
    internal static string FormatHost(IPAddress address) => address.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{FormatSdpAddress(address)}]" : address.ToString();


    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref this.disposed, 1) == 1)
            return;

        this.lifetime.Cancel();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            if (this.session != null)
                await this.rtsp.Send(RtspMessage.Request("TEARDOWN", this.uri), cts.Token, throwOnError: false).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            this.logger.LogDebug(ex, "TEARDOWN failed - closing anyway");
        }

        this.rtp.Dispose();
        await this.rtsp.DisposeAsync().ConfigureAwait(false);
        this.lifetime.Dispose();
    }
}


internal enum RaopEncryption
{
    None,
    Rsa
}
