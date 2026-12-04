using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Shiny.AirPlay.Protocol.Crypto;
using Shiny.AirPlay.Protocol.Hap;
using Shiny.AirPlay.Protocol.Plist;
using Shiny.AirPlay.Protocol.Raop;
using Shiny.AirPlay.Protocol.Rtp;
using Shiny.AirPlay.Protocol.Rtsp;

namespace Shiny.AirPlay.Protocol.AirPlay2;


/// <summary>
/// AirPlay 2 realtime audio (stream type 96): HomeKit pairing (transient or pair-verify), an encrypted RTSP
/// control channel, the two-phase binary-plist SETUP, an event channel, and ALAC RTP packets sealed with
/// ChaCha20-Poly1305 under a per-stream key. NTP timing, so no PTP clock is needed.
/// </summary>
internal sealed class AirPlay2Transport : IAirPlayTransport
{
    const int StreamTypeRealtime = 96;
    const int CompressionAlac = 2;
    const long AudioFormatAlac44100x16x2 = 0x40000;

    readonly RtspClient rtsp;
    readonly RtpAudioSender rtp;
    readonly ILogger logger;
    readonly string uri;
    readonly CancellationTokenSource lifetime = new();
    RtspConnection? events;
    int disposed;


    AirPlay2Transport(RtspClient rtsp, RtpAudioSender rtp, string uri, string activeRemote, ILogger logger)
    {
        this.rtsp = rtsp;
        this.rtp = rtp;
        this.uri = uri;
        this.ActiveRemote = activeRemote;
        this.logger = logger;
    }


    public AirPlayProtocol Protocol => AirPlayProtocol.AirPlay2;
    public TimeSpan Latency { get; private set; } = TimeSpan.FromSeconds(2);
    public string ActiveRemote { get; }
    public event EventHandler<Exception?>? Closed;


    public static async Task<AirPlay2Transport> Connect(
        IPEndPoint endPoint,
        AirPlayDevice device,
        AirPlayConnectOptions options,
        AirPlayTransportContext context,
        ILogger logger,
        CancellationToken ct
    )
    {
        var connection = await RtspConnection.Connect(endPoint, options.ConnectTimeout, ct).ConfigureAwait(false);
        var rtsp = new RtspClient(connection, logger) { Password = options.Password, DigestUser = "AirPlay" };
        var rtp = new RtpAudioSender(endPoint.AddressFamily, logger);
        var local = connection.LocalEndPoint.Address.IsIPv4MappedToIPv6
            ? connection.LocalEndPoint.Address.MapToIPv4()
            : connection.LocalEndPoint.Address;
        var sessionId = ((uint)Random.Shared.Next()).ToString(CultureInfo.InvariantCulture);
        var transport = new AirPlay2Transport(rtsp, rtp, $"rtsp://{RaopTransport.FormatHost(local)}/{sessionId}", context.ActiveRemote, logger);

        try
        {
            rtsp.DefaultHeaders["User-Agent"] = "AirPlay/550.10";
            rtsp.DefaultHeaders["Client-Instance"] = context.DacpId;
            rtsp.DefaultHeaders["DACP-ID"] = context.DacpId;
            rtsp.DefaultHeaders["Active-Remote"] = context.ActiveRemote;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(options.ConnectTimeout);
            await transport.Setup(device, endPoint.Address, options, context, timeout.Token).ConfigureAwait(false);
            return transport;
        }
        catch
        {
            await transport.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }


    async Task Setup(AirPlayDevice device, IPAddress remote, AirPlayConnectOptions options, AirPlayTransportContext context, CancellationToken ct)
    {
        byte[] shared;
        if (context.Credentials != null && context.Identity != null)
        {
            shared = await HapPairing.Verify(this.rtsp, context.Identity, context.Credentials, ct).ConfigureAwait(false);
        }
        else if (device.Pairing == AirPlayPairingRequirement.Pin)
        {
            throw new AirPlayPairingRequiredException(device);
        }
        else
        {
            try
            {
                shared = await HapPairing.TransientSetup(this.rtsp, ct).ConfigureAwait(false);
            }
            catch (AirPlayAuthenticationException ex) when (ex is not AirPlayAccessDeniedException)
            {
                this.logger.LogInformation(ex, "Transient pairing with '{Device}' was refused", device.Name);
                throw new AirPlayPairingRequiredException(device);
            }
        }

        var (writeKey, readKey) = HapPairing.ControlKeys(shared);
        this.rtsp.Connection.EnableEncryption(writeKey, readKey);

        // phase 1 - the session, our timing port, and the event channel
        var info = new Dictionary<string, object>
        {
            ["deviceID"] = context.SenderDeviceId,
            ["macAddress"] = context.SenderDeviceId,
            ["sessionUUID"] = Guid.NewGuid().ToString().ToUpperInvariant(),
            ["timingPort"] = (long)this.rtp.LocalTimingPort,
            ["timingProtocol"] = "NTP",
            ["isMultiSelectAirPlay"] = true,
            ["groupContainsGroupLeader"] = false,
            ["model"] = "iPhone14,3",
            ["name"] = context.SenderName,
            ["osName"] = "iPhone OS",
            ["osVersion"] = "17.0",
            ["osBuildVersion"] = "21A329",
            ["sourceVersion"] = "690.7.1",
            ["senderSupportsRelay"] = false,
            ["statsCollectionEnabled"] = false
        };
        var phase1 = await this.SendPlist("SETUP", info, ct).ConfigureAwait(false);
        if (phase1.TryGetValue("eventPort", out var eventPortValue) && Convert.ToInt32(eventPortValue, CultureInfo.InvariantCulture) is var eventPort and > 0)
            await this.OpenEventChannel(new IPEndPoint(remote, eventPort), shared, ct).ConfigureAwait(false);

        // phase 2 - the realtime audio stream
        var streamKey = RandomNumberGenerator.GetBytes(32);
        var streams = new Dictionary<string, object>
        {
            ["streams"] = new List<object>
            {
                new Dictionary<string, object>
                {
                    ["type"] = (long)StreamTypeRealtime,
                    ["audioFormat"] = AudioFormatAlac44100x16x2,
                    ["audioMode"] = "default",
                    ["ct"] = (long)CompressionAlac,
                    ["spf"] = (long)RtpAudioSender.FramesPerPacket,
                    ["sr"] = (long)RtpAudioSender.SampleRate,
                    ["shk"] = streamKey,
                    ["controlPort"] = (long)this.rtp.LocalControlPort,
                    ["isMedia"] = true,
                    ["latencyMin"] = 11025L,
                    ["latencyMax"] = 88200L,
                    ["supportsDynamicStreamID"] = false,
                    ["streamConnectionID"] = (long)this.rtp.Ssrc
                }
            }
        };
        var phase2 = await this.SendPlist("SETUP", streams, ct).ConfigureAwait(false);
        var stream = (phase2.TryGetValue("streams", out var list) && list is List<object> items && items.Count > 0 ? items[0] : null) as Dictionary<string, object>
            ?? throw new AirPlayException($"'{device.Name}' did not return an audio stream from SETUP");

        var dataPort = Convert.ToInt32(stream["dataPort"], CultureInfo.InvariantCulture);
        var controlPort = stream.TryGetValue("controlPort", out var cp) ? Convert.ToInt32(cp, CultureInfo.InvariantCulture) : dataPort + 1;
        this.rtp.SetRemote(remote, dataPort, controlPort);
        this.rtp.SetPacketBuilder(ChaChaPacketBuilder(streamKey));

        var record = RtspMessage.Request("RECORD", this.uri);
        record.Headers["Range"] = "npt=0-";
        record.Headers["RTP-Info"] = $"seq={this.rtp.NextSequence};rtptime={this.rtp.NextTimestamp}";
        await this.rtsp.Send(record, ct).ConfigureAwait(false);

        this.Latency = TimeSpan.FromSeconds(this.rtp.LatencyFrames / (double)RtpAudioSender.SampleRate);
        this.rtp.MarkDiscontinuity();

        if (options.Volume is double volume)
            await this.SetVolume(volume, ct).ConfigureAwait(false);

        _ = this.Feedback(this.lifetime.Token);
    }


    async Task<Dictionary<string, object>> SendPlist(string method, Dictionary<string, object> body, CancellationToken ct)
    {
        var request = RtspMessage.Request(method, this.uri).WithBody(BinaryPlist.Write(body), "application/x-apple-binary-plist");
        var response = await this.rtsp.Send(request, ct).ConfigureAwait(false);
        if (response.Body.Length == 0)
            return new Dictionary<string, object>();

        return BinaryPlist.Read(response.Body) as Dictionary<string, object> ?? new Dictionary<string, object>();
    }


    async Task OpenEventChannel(IPEndPoint endPoint, byte[] shared, CancellationToken ct)
    {
        this.events = await RtspConnection.Connect(endPoint, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        var (writeKey, readKey) = HapPairing.EventKeys(shared);
        this.events.EnableEncryption(writeKey, readKey);
        _ = this.EventLoop(this.events, this.lifetime.Token);
    }


    async Task EventLoop(RtspConnection connection, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var request = await connection.Read(ct).ConfigureAwait(false);
                if (request == null)
                    return;

                this.logger.LogTrace("AirPlay 2 event: {Request}", request);
                var response = RtspMessage.Response(200, "OK");
                response.Headers["CSeq"] = request.Headers["CSeq"] ?? "0";
                response.Headers["Server"] = "AirTunes/550.10";
                await connection.Write(response, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            this.logger.LogDebug(ex, "AirPlay 2 event channel ended");
        }
    }


    async Task Feedback(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                await this.rtsp.Send(RtspMessage.Request("POST", "/feedback"), ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            this.logger.LogInformation(ex, "AirPlay 2 feedback failed - the device dropped the session");
            this.Closed?.Invoke(this, ex);
        }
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
        => this.rtsp.Send(RtspMessage.Request("SET_PARAMETER", this.uri).WithBody(RaopTransport.ProgressParameter(this.rtp, position, duration), "text/parameters"), ct);


    public async Task Flush(CancellationToken ct)
    {
        var flush = RtspMessage.Request("FLUSH", this.uri);
        flush.Headers["RTP-Info"] = $"seq={this.rtp.NextSequence};rtptime={this.rtp.NextTimestamp}";
        await this.rtsp.Send(flush, ct).ConfigureAwait(false);
        this.rtp.MarkDiscontinuity();
    }


    /// <summary>
    /// Realtime packets: RTP header in the clear, payload sealed with the stream key, AAD = header bytes 4..11
    /// (timestamp + SSRC), then the 16-byte tag and the 8-byte nonce the receiver rebuilds the IV from.
    /// </summary>
    internal static RtpPacketBuilder ChaChaPacketBuilder(byte[] key)
    {
        ulong counter = 0;
        return (header, frame, packet) =>
        {
            header.CopyTo(packet);
            Span<byte> nonce = stackalloc byte[12];
            nonce.Clear();
            BinaryPrimitives.WriteUInt64LittleEndian(nonce[4..], counter++);
            ChaCha20Poly1305Cipher.Encrypt(
                key,
                nonce,
                frame,
                header.Slice(4, 8),
                packet.Slice(header.Length, frame.Length),
                packet.Slice(header.Length + frame.Length, 16)
            );
            nonce[4..].CopyTo(packet[(header.Length + frame.Length + 16)..]);
            return header.Length + frame.Length + 16 + 8;
        };
    }


    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref this.disposed, 1) == 1)
            return;

        this.lifetime.Cancel();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            if (this.rtsp.Connection.IsEncrypted)
            {
                var teardown = RtspMessage.Request("TEARDOWN", this.uri).WithBody(BinaryPlist.Write(new Dictionary<string, object>
                {
                    ["streams"] = new List<object> { new Dictionary<string, object> { ["type"] = (long)StreamTypeRealtime } }
                }), "application/x-apple-binary-plist");
                await this.rtsp.Send(teardown, cts.Token, throwOnError: false).ConfigureAwait(false);
                await this.rtsp.Send(RtspMessage.Request("TEARDOWN", this.uri), cts.Token, throwOnError: false).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            this.logger.LogDebug(ex, "TEARDOWN failed - closing anyway");
        }

        this.rtp.Dispose();
        if (this.events != null)
            await this.events.DisposeAsync().ConfigureAwait(false);

        await this.rtsp.DisposeAsync().ConfigureAwait(false);
        this.lifetime.Dispose();
    }
}
