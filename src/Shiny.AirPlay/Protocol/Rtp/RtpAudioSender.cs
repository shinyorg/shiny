using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Shiny.AirPlay.Protocol.Audio;

namespace Shiny.AirPlay.Protocol.Rtp;


/// <summary>
/// Builds a full RTP audio packet: writes <paramref name="header"/> (12 bytes, already filled) plus the
/// (possibly encrypted) payload into <paramref name="packet"/> and returns the packet length.
/// </summary>
internal delegate int RtpPacketBuilder(ReadOnlySpan<byte> header, ReadOnlySpan<byte> alacFrame, Span<byte> packet);


/// <summary>
/// The RTP side of an AirPlay audio stream, shared by RAOP and AirPlay 2 realtime audio: ALAC framing,
/// sequence numbers and timestamps, sync packets on the control port, retransmits, and the NTP timing
/// responder the receiver queries.
/// </summary>
internal sealed class RtpAudioSender : IDisposable
{
    public const int FramesPerPacket = 352;
    public const int SampleRate = 44100;
    const int ResendHistory = 1024;   // ~8 seconds of packets

    readonly ILogger logger;
    readonly UdpClient dataSocket;
    readonly UdpClient controlSocket;
    readonly UdpClient timingSocket;
    readonly CancellationTokenSource cts = new();
    readonly byte[][] history = new byte[ResendHistory][];
    readonly int[] historyLength = new int[ResendHistory];
    readonly ushort[] historySeq = new ushort[ResendHistory];
    readonly byte[] alacBuffer = new byte[AlacEncoder.MaxFrameSize(FramesPerPacket)];
    readonly byte[] packetBuffer = new byte[AlacEncoder.MaxFrameSize(FramesPerPacket) + 64];
    readonly object sendLock = new();
    IPEndPoint? remoteData;
    IPEndPoint? remoteControl;
    RtpPacketBuilder builder = (header, frame, packet) =>
    {
        header.CopyTo(packet);
        frame.CopyTo(packet[header.Length..]);
        return header.Length + frame.Length;
    };
    ushort sequence;
    uint timestamp;
    uint lastSyncTimestamp;
    bool firstPacket = true;
    bool sendSyncNext = true;


    public RtpAudioSender(AddressFamily family, ILogger logger)
    {
        this.logger = logger;
        this.dataSocket = Bind(family);
        this.controlSocket = Bind(family);
        this.timingSocket = Bind(family);
        this.Ssrc = (uint)Random.Shared.Next();
        this.sequence = (ushort)Random.Shared.Next(ushort.MaxValue);
        this.timestamp = (uint)Random.Shared.Next();
        this.lastSyncTimestamp = this.timestamp;

        _ = this.ControlLoop(this.cts.Token);
        _ = this.TimingLoop(this.cts.Token);
    }


    public uint Ssrc { get; }
    public int LocalControlPort => ((IPEndPoint)this.controlSocket.Client.LocalEndPoint!).Port;
    public int LocalTimingPort => ((IPEndPoint)this.timingSocket.Client.LocalEndPoint!).Port;
    public ushort NextSequence => this.sequence;
    public uint NextTimestamp => this.timestamp;

    /// <summary>
    /// Frames between "sent" and "heard", carried in sync packets. The receiver adds its own
    /// Audio-Latency on top.
    /// </summary>
    public uint LatencyFrames { get; set; } = 77175;


    public void SetPacketBuilder(RtpPacketBuilder packetBuilder) => this.builder = packetBuilder;


    public void SetRemote(IPAddress address, int dataPort, int controlPort)
    {
        this.remoteData = new IPEndPoint(address, dataPort);
        this.remoteControl = new IPEndPoint(address, controlPort);
    }


    /// <summary>The next packet starts a new run (after RECORD or FLUSH): marker bit + an immediate sync.</summary>
    public void MarkDiscontinuity()
    {
        lock (this.sendLock)
        {
            this.firstPacket = true;
            this.sendSyncNext = true;
        }
    }


    /// <summary>Sends one packet of <see cref="FramesPerPacket"/> stereo s16le frames (shorter is padded with silence).</summary>
    public void Send(ReadOnlySpan<byte> pcm)
    {
        if (this.remoteData == null)
            throw new InvalidOperationException("SetRemote has not been called");

        lock (this.sendLock)
        {
            if (this.sendSyncNext || unchecked(this.timestamp - this.lastSyncTimestamp) >= SampleRate)
            {
                this.SendSync(this.sendSyncNext);
                this.sendSyncNext = false;
                this.lastSyncTimestamp = this.timestamp;
            }

            Span<byte> padded = stackalloc byte[FramesPerPacket * 4];
            padded.Clear();
            pcm[..Math.Min(pcm.Length, padded.Length)].CopyTo(padded);
            ReadOnlySpan<byte> source = padded;

            var alacLength = AlacEncoder.EncodeUncompressed(source[..(FramesPerPacket * 4)], 2, this.alacBuffer);

            Span<byte> header = stackalloc byte[12];
            header[0] = 0x80;
            header[1] = (byte)(this.firstPacket ? 0xE0 : 0x60);
            BinaryPrimitives.WriteUInt16BigEndian(header[2..], this.sequence);
            BinaryPrimitives.WriteUInt32BigEndian(header[4..], this.timestamp);
            BinaryPrimitives.WriteUInt32BigEndian(header[8..], this.Ssrc);

            var length = this.builder(header, this.alacBuffer.AsSpan(0, alacLength), this.packetBuffer);
            this.Transmit(this.dataSocket, this.packetBuffer.AsSpan(0, length), this.remoteData);

            var slot = this.sequence % ResendHistory;
            var stored = this.history[slot];
            if (stored == null || stored.Length < length)
            {
                stored = new byte[this.packetBuffer.Length];
                this.history[slot] = stored;
            }
            this.packetBuffer.AsSpan(0, length).CopyTo(stored);
            this.historyLength[slot] = length;
            this.historySeq[slot] = this.sequence;

            this.firstPacket = false;
            this.sequence++;
            this.timestamp += FramesPerPacket;
        }
    }


    void SendSync(bool first)
    {
        if (this.remoteControl == null)
            return;

        Span<byte> sync = stackalloc byte[20];
        sync[0] = (byte)(first ? 0x90 : 0x80);
        sync[1] = 0xD4;
        BinaryPrimitives.WriteUInt16BigEndian(sync[2..], 7);
        BinaryPrimitives.WriteUInt32BigEndian(sync[4..], unchecked(this.timestamp - this.LatencyFrames));
        NtpClock.Write(sync[8..], NtpClock.Now());
        BinaryPrimitives.WriteUInt32BigEndian(sync[16..], this.timestamp);
        this.Transmit(this.controlSocket, sync, this.remoteControl);
    }


    void Transmit(UdpClient socket, ReadOnlySpan<byte> datagram, IPEndPoint endPoint)
    {
        try
        {
            socket.Client.SendTo(datagram, SocketFlags.None, endPoint);
        }
        catch (SocketException ex)
        {
            // UDP to a receiver that just went away - the RTSP connection will notice and close the session
            this.logger.LogDebug(ex, "UDP send to {EndPoint} failed", endPoint);
        }
    }


    async Task ControlLoop(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var result = await this.controlSocket.ReceiveAsync(ct).ConfigureAwait(false);
                var buffer = result.Buffer;
                if (buffer.Length >= 8 && (buffer[1] & 0x7F) == 0x55)
                    this.Resend(BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(4)), BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(6)), result.RemoteEndPoint);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            this.logger.LogDebug(ex, "RTP control loop ended");
        }
    }


    void Resend(ushort first, ushort count, IPEndPoint requester)
    {
        lock (this.sendLock)
        {
            for (var i = 0; i < Math.Min((int)count, ResendHistory); i++)
            {
                var seq = (ushort)(first + i);
                var slot = seq % ResendHistory;
                var packet = this.history[slot];
                if (packet != null && this.historySeq[slot] == seq)
                {
                    var length = this.historyLength[slot];
                    var resend = new byte[length + 4];
                    resend[0] = 0x80;
                    resend[1] = 0xD6;
                    BinaryPrimitives.WriteUInt16BigEndian(resend.AsSpan(2), seq);
                    packet.AsSpan(0, length).CopyTo(resend.AsSpan(4));
                    this.Transmit(this.controlSocket, resend, this.remoteControl ?? requester);
                }
            }
        }
    }


    async Task TimingLoop(CancellationToken ct)
    {
        var response = new byte[32];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var result = await this.timingSocket.ReceiveAsync(ct).ConfigureAwait(false);
                var request = result.Buffer;
                if (request.Length >= 32 && (request[1] & 0x7F) == 0x52)
                {
                    var now = NtpClock.Now();
                    response.AsSpan().Clear();
                    response[0] = 0x80;
                    response[1] = 0xD3;
                    BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(2), 7);
                    request.AsSpan(24, 8).CopyTo(response.AsSpan(8));
                    NtpClock.Write(response.AsSpan(16), now);
                    NtpClock.Write(response.AsSpan(24), NtpClock.Now());
                    this.Transmit(this.timingSocket, response, result.RemoteEndPoint);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            this.logger.LogDebug(ex, "RTP timing loop ended");
        }
    }


    static UdpClient Bind(AddressFamily family)
    {
        var any = family == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any;
        var client = new UdpClient(family);
        client.Client.Bind(new IPEndPoint(any, 0));
        return client;
    }


    public void Dispose()
    {
        this.cts.Cancel();
        this.dataSocket.Dispose();
        this.controlSocket.Dispose();
        this.timingSocket.Dispose();
        this.cts.Dispose();
    }
}
