using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Shiny.AirPlay.Infrastructure;
using Shiny.AirPlay.Protocol.Audio;

namespace Shiny.AirPlay.Protocol.Receiver;


/// <summary>
/// The receiving half of one RAOP stream: UDP data/control/timing sockets, AES-CBC decryption, ALAC (or L16)
/// decoding, a sequence-indexed jitter buffer with retransmit requests, and a playout thread that feeds
/// either the speaker output or <see cref="ReadAudio"/> at real-time pace.
/// </summary>
internal sealed class RaopStream : IDisposable
{
    const int Slots = 2048;    // ~16 s of 352-frame packets

    readonly ILogger logger;
    readonly UdpClient data;
    readonly UdpClient control;
    readonly UdpClient timing;
    readonly CancellationTokenSource cts = new();
    readonly Aes? aes;
    readonly byte[]? iv;
    readonly AlacDecoder? alac;
    readonly bool pcmBigEndian;
    readonly int framesPerPacket;
    readonly object gate = new();
    readonly object decodeGate = new();   // the data and control (retransmit) loops both decode - ALAC and Aes keep state
    readonly byte[]?[] slots = new byte[Slots][];
    readonly int[] slotLength = new int[Slots];
    readonly ushort[] slotSeq = new ushort[Slots];
    readonly uint[] slotTimestamp = new uint[Slots];
    readonly IAudioOutput? output;
    readonly Channel<AirPlayAudioFrame>? manual;
    readonly TimeSpan bufferLatency;
    readonly Thread playout;
    readonly SemaphoreSlim arrived = new(0, int.MaxValue);
    IPEndPoint? senderControl;
    bool haveAny;
    ushort highestSeq;
    ushort nextSeq;
    bool playing;
    long bufferingSince;
    ushort flushBelow;
    bool flushPending;
    ushort resendSeq;
    double volume = 1;


    public RaopStream(
        IPAddress senderAddress,
        int senderControlPort,
        RaopSdp sdp,
        IAudioOutput? output,
        TimeSpan bufferLatency,
        ILogger logger
    )
    {
        this.logger = logger;
        this.output = output;
        this.bufferLatency = bufferLatency;

        // validate everything that came off the network before taking any sockets, so a bad ANNOUNCE leaks nothing
        var (format, alacConfig, framesPerPacket) = sdp.ResolveFormat();
        this.Format = format;
        this.framesPerPacket = framesPerPacket;
        this.pcmBigEndian = alacConfig == null;
        this.alac = alacConfig == null ? null : new AlacDecoder(alacConfig);
        if (sdp.RsaAesKey != null && sdp.AesIv != null)
        {
            var aesKey = Raop.AirPortKey.DecryptAesKey(sdp.RsaAesKey);
            this.aes = Aes.Create();
            this.aes.Key = aesKey;
            this.iv = sdp.AesIv;
        }

        var family = senderAddress.AddressFamily;
        UdpClient? data = null;
        UdpClient? control = null;
        try
        {
            data = Bind(family);
            control = Bind(family);
            this.timing = Bind(family);
        }
        catch
        {
            data?.Dispose();
            control?.Dispose();
            this.aes?.Dispose();
            throw;
        }
        this.data = data;
        this.control = control;
        if (senderControlPort > 0)
            this.senderControl = new IPEndPoint(senderAddress, senderControlPort);

        if (output == null)
        {
            this.manual = Channel.CreateBounded<AirPlayAudioFrame>(new BoundedChannelOptions(64)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = false,
                SingleWriter = true
            });
        }

        this.playout = new Thread(this.PlayoutLoop) { IsBackground = true, Name = "AirPlay receiver playout", Priority = ThreadPriority.AboveNormal };
    }


    public AirPlayAudioFormat Format { get; }
    public int DataPort => ((IPEndPoint)this.data.Client.LocalEndPoint!).Port;
    public int ControlPort => ((IPEndPoint)this.control.Client.LocalEndPoint!).Port;
    public int TimingPort => ((IPEndPoint)this.timing.Client.LocalEndPoint!).Port;


    public void Start()
    {
        this.output?.Start(this.Format);
        _ = this.ReceiveLoop(this.data, this.cts.Token);
        _ = this.ReceiveLoop(this.control, this.cts.Token);
        _ = this.DrainTiming(this.cts.Token);
        this.playout.Start();
    }


    public void SetVolume(double v)
    {
        this.volume = v;
        // perceptual: AirPlay's 0..1 is linear in dB over -30..0
        this.output?.SetVolume(v <= 0 ? 0 : Math.Pow(10, (-30 + 30 * v) / 20));
    }


    public double Volume => this.volume;


    public void Flush(ushort? untilSeq)
    {
        lock (this.gate)
        {
            Array.Clear(this.slots);
            this.playing = false;
            this.haveAny = false;
            if (untilSeq is ushort seq)
            {
                this.flushBelow = seq;
                this.flushPending = true;
            }
        }
        this.output?.Flush();
    }


    public IAsyncEnumerable<AirPlayAudioFrame> ReadAudio(CancellationToken ct)
    {
        if (this.manual == null)
            throw new InvalidOperationException("The receiver is playing audio itself - start it with AirPlayPlaybackMode.Manual to read the audio");

        return this.manual.Reader.ReadAllAsync(ct);
    }


    async Task ReceiveLoop(UdpClient socket, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var result = await socket.ReceiveAsync(ct).ConfigureAwait(false);
                this.OnDatagram(result.Buffer);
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
            this.logger.LogDebug(ex, "RAOP receive loop ended");
        }
    }


    async Task DrainTiming(CancellationToken ct)
    {
        // we don't discipline a clock - playout is paced by the output device - but drain replies so the socket never fills
        try
        {
            while (!ct.IsCancellationRequested)
                await this.timing.ReceiveAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            this.logger.LogDebug(ex, "RAOP timing loop ended");
        }
    }


    internal void OnDatagram(byte[] packet)
    {
        if (packet.Length < 12)
            return;

        var type = packet[1] & 0x7F;
        if (type == 0x60)
            this.OnAudio(packet.AsSpan());
        else if (type == 0x56 && packet.Length > 16)
            this.OnAudio(packet.AsSpan(4));   // retransmitted packet wrapped in a 4-byte header
        // 0x54 sync packets are ignored - playout is paced by the output, not by the sender's clock
    }


    void OnAudio(ReadOnlySpan<byte> packet)
    {
        var seq = BinaryPrimitives.ReadUInt16BigEndian(packet[2..]);
        var timestamp = BinaryPrimitives.ReadUInt32BigEndian(packet[4..]);
        var payload = packet[12..];

        var pcm = new byte[this.alac?.MaxOutputBytes ?? Math.Max(this.framesPerPacket, 4096) * this.Format.Channels * 2];
        var length = this.Decode(payload, pcm);
        if (length <= 0)
            return;

        (ushort From, ushort Count)? missing = null;
        lock (this.gate)
        {
            if (this.flushPending)
            {
                if ((short)(seq - this.flushBelow) < 0)
                    return;

                this.flushPending = false;
            }

            if (!this.haveAny)
            {
                this.haveAny = true;
                this.highestSeq = seq;
                this.nextSeq = seq;
                this.bufferingSince = Stopwatch.GetTimestamp();
            }
            else if ((short)(seq - this.nextSeq) < 0)
            {
                return;  // arrived after its turn - already played (or skipped as silence)
            }
            else if ((short)(seq - this.highestSeq) > 1)
            {
                var gap = (ushort)(seq - this.highestSeq - 1);
                if (gap < 512)
                    missing = ((ushort)(this.highestSeq + 1), gap);
            }

            if ((short)(seq - this.highestSeq) > 0)
                this.highestSeq = seq;

            var slot = seq % Slots;
            this.slots[slot] = pcm;
            this.slotLength[slot] = length;
            this.slotSeq[slot] = seq;
            this.slotTimestamp[slot] = timestamp;
        }

        if (missing is { } m)
            this.RequestResend(m.From, m.Count);

        this.arrived.Release();
    }


    int Decode(ReadOnlySpan<byte> payload, byte[] pcm)
    {
        try
        {
            lock (this.decodeGate)
                return this.DecodeCore(payload, pcm);
        }
        catch (Exception ex)
        {
            this.logger.LogDebug(ex, "Dropping an audio packet that would not decode");
            return 0;
        }
    }


    int DecodeCore(ReadOnlySpan<byte> payload, byte[] pcm)
    {
        byte[] clear;
        if (this.aes != null)
        {
            clear = payload.ToArray();
            var encrypted = clear.Length / 16 * 16;
            if (encrypted > 0)
                this.aes.DecryptCbc(clear.AsSpan(0, encrypted), this.iv, clear.AsSpan(0, encrypted), PaddingMode.None);
        }
        else
        {
            clear = payload.ToArray();
        }

        if (this.alac != null)
            return this.alac.Decode(clear, pcm);

        // L16: big-endian to little-endian
        var count = Math.Min(clear.Length, pcm.Length) & ~1;
        for (var i = 0; i < count; i += 2)
        {
            pcm[i] = this.pcmBigEndian ? clear[i + 1] : clear[i];
            pcm[i + 1] = this.pcmBigEndian ? clear[i] : clear[i + 1];
        }
        return count;
    }


    void RequestResend(ushort first, ushort count)
    {
        if (this.senderControl == null)
            return;

        Span<byte> request = stackalloc byte[8];
        request[0] = 0x80;
        request[1] = 0xD5;
        BinaryPrimitives.WriteUInt16BigEndian(request[2..], this.resendSeq++);
        BinaryPrimitives.WriteUInt16BigEndian(request[4..], first);
        BinaryPrimitives.WriteUInt16BigEndian(request[6..], count);
        try
        {
            this.control.Client.SendTo(request, SocketFlags.None, this.senderControl);
        }
        catch (SocketException ex)
        {
            this.logger.LogDebug(ex, "Resend request failed");
        }
    }


    void PlayoutLoop()
    {
        // this is a raw thread - anything escaping it takes the whole process down, so everything is inside the try
        try
        {
            var silence = new byte[this.framesPerPacket * this.Format.BytesPerFrame];
            var frameTime = TimeSpan.FromSeconds(this.framesPerPacket / (double)this.Format.SampleRate);
            var clock = Stopwatch.StartNew();
            long emitted = 0;

            while (!this.cts.IsCancellationRequested)
            {
                byte[]? pcm = null;
                var length = 0;
                uint timestamp = 0;
                var wait = false;

                lock (this.gate)
                {
                    if (!this.playing)
                    {
                        // buffering: start once we have held audio for the buffer latency
                        if (this.haveAny && Stopwatch.GetElapsedTime(this.bufferingSince) >= this.bufferLatency)
                        {
                            this.playing = true;
                            clock.Restart();
                            emitted = 0;
                        }
                        else
                        {
                            wait = true;
                        }
                    }

                    if (this.playing)
                    {
                        var slot = this.nextSeq % Slots;
                        if (this.slots[slot] != null && this.slotSeq[slot] == this.nextSeq)
                        {
                            pcm = this.slots[slot];
                            length = this.slotLength[slot];
                            timestamp = this.slotTimestamp[slot];
                            this.slots[slot] = null;
                            this.nextSeq++;
                        }
                        else if ((short)(this.highestSeq - this.nextSeq) > 0)
                        {
                            // lost - newer audio is waiting, so play silence for this slot
                            pcm = silence;
                            length = silence.Length;
                            this.nextSeq++;
                        }
                        else
                        {
                            // ran dry (sender paused or stalled) - rebuffer from the next packet
                            this.playing = false;
                            this.haveAny = false;
                            wait = true;
                        }
                    }
                }

                if (wait)
                {
                    this.arrived.Wait(TimeSpan.FromMilliseconds(20));
                }
                else if (pcm != null)
                {
                    this.Emit(pcm, length, timestamp);
                    emitted++;

                    // manual mode has no device to block on - pace by the clock
                    if (this.output == null)
                    {
                        var ahead = emitted * frameTime - clock.Elapsed;
                        if (ahead > TimeSpan.FromMilliseconds(5))
                            Thread.Sleep(ahead);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "The AirPlay receiver playout thread failed");
        }
    }


    void Emit(byte[] pcm, int length, uint timestamp)
    {
        if (this.output != null)
        {
            this.output.Write(pcm.AsSpan(0, length));
        }
        else
        {
            var copy = pcm.AsSpan(0, length).ToArray();
            this.manual!.Writer.TryWrite(new AirPlayAudioFrame(copy, timestamp));
        }
    }


    static UdpClient Bind(AddressFamily family)
    {
        var client = new UdpClient(family);
        client.Client.Bind(new IPEndPoint(family == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0));
        return client;
    }


    public void Dispose()
    {
        this.cts.Cancel();
        this.data.Dispose();
        this.control.Dispose();
        this.timing.Dispose();
        if (Thread.CurrentThread != this.playout && this.playout.IsAlive)
            this.playout.Join(TimeSpan.FromSeconds(1));

        try
        {
            this.output?.Stop();
        }
        catch (Exception ex)
        {
            this.logger.LogDebug(ex, "Stopping the audio output failed");
        }
        this.output?.Dispose();
        this.manual?.Writer.TryComplete();
        this.aes?.Dispose();
        this.arrived.Dispose();
        this.cts.Dispose();
    }
}
