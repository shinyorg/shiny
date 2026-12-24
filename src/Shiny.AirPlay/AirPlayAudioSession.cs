using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Shiny.AirPlay.Infrastructure;
using Shiny.AirPlay.Protocol;
using Shiny.AirPlay.Protocol.Rtp;

namespace Shiny.AirPlay;


/// <summary>
/// Paces PCM into a transport in real time: a ring buffer the app (or system capture) fills, drained by a
/// dedicated pump thread at 44100 / 352 packets a second. When the ring runs dry the pump sends silence,
/// so the receiver's clock keeps running and it never stalls.
/// </summary>
internal sealed class AirPlayAudioSession : IAirPlayAudioSession
{
    const int PacketBytes = RtpAudioSender.FramesPerPacket * 4;
    static readonly int RingBytes = AirPlayAudioFormat.Default.BytesPerSecond / 2;   // 500 ms of headroom for Write

    readonly IAirPlayTransport transport;
    readonly IAirPlayPlatform platform;
    readonly ILogger logger;
    readonly Action<AirPlayAudioSession> onClosed;
    readonly PcmRing ring = new(RingBytes);
    readonly IDisposable backgroundWork;
    readonly Thread pump;
    readonly SemaphoreSlim captureLock = new(1, 1);
    volatile bool running = true;
    volatile bool paused;
    ISystemAudioCapture? capture;
    int disposed;


    public AirPlayAudioSession(
        AirPlayDevice device,
        IAirPlayTransport transport,
        IAirPlayPlatform platform,
        double? initialVolume,
        ILogger logger,
        Action<AirPlayAudioSession> onClosed
    )
    {
        this.Device = device;
        this.transport = transport;
        this.platform = platform;
        this.logger = logger;
        this.onClosed = onClosed;
        this.Volume = initialVolume ?? 0.5;
        this.backgroundWork = platform.BeginBackgroundWork(AirPlayBackgroundWork.Sending);
        this.transport.Closed += this.OnTransportClosed;

        this.pump = new Thread(this.PumpLoop)
        {
            IsBackground = true,
            Name = $"AirPlay pump ({device.Name})",
            Priority = ThreadPriority.AboveNormal
        };
        this.SetState(AirPlaySessionState.Streaming);
        this.pump.Start();
    }


    public AirPlayDevice Device { get; }
    public AirPlayProtocol Protocol => this.transport.Protocol;
    public AirPlaySessionState State { get; private set; } = AirPlaySessionState.Connecting;
    public event EventHandler<AirPlaySessionState>? StateChanged;
    public AirPlayAudioFormat Format => AirPlayAudioFormat.Default;
    public TimeSpan Latency => this.transport.Latency;
    public double Volume { get; private set; }
    public bool IsStreamingSystemAudio => this.capture != null;
    public event EventHandler<AirPlayRemoteCommand>? RemoteCommand;
    internal string ActiveRemote => this.transport.ActiveRemote;


    public async ValueTask Write(ReadOnlyMemory<byte> pcm, CancellationToken ct = default)
    {
        this.ThrowIfClosed();
        if (this.capture != null)
            throw new InvalidOperationException("System audio is being streamed - call StopSystemAudio before writing");

        var remaining = pcm;
        while (remaining.Length > 0)
        {
            var taken = this.ring.TryWrite(remaining.Span);
            remaining = remaining[taken..];
            if (remaining.Length > 0)
            {
                await this.ring.WaitForSpace(ct).ConfigureAwait(false);
                this.ThrowIfClosed();
            }
        }
    }


    public async Task SetVolume(double volume, CancellationToken ct = default)
    {
        this.ThrowIfClosed();
        var v = Math.Clamp(volume, 0, 1);
        await this.transport.SetVolume(v, ct).ConfigureAwait(false);
        this.Volume = v;
    }


    public Task SetMetadata(AirPlayMetadata metadata, CancellationToken ct = default)
    {
        this.ThrowIfClosed();
        if (metadata.Artwork != null && metadata.ArtworkMimeType == null)
            throw new ArgumentException("ArtworkMimeType is required with Artwork", nameof(metadata));

        return this.transport.SetMetadata(metadata, ct);
    }


    public Task SetProgress(TimeSpan position, TimeSpan duration, CancellationToken ct = default)
    {
        this.ThrowIfClosed();
        return this.transport.SetProgress(position, duration, ct);
    }


    public async Task Pause(CancellationToken ct = default)
    {
        this.ThrowIfClosed();
        if (this.paused)
            return;

        this.paused = true;
        this.ring.Clear();
        await this.transport.Flush(ct).ConfigureAwait(false);
        this.SetState(AirPlaySessionState.Paused);
    }


    public Task Resume(CancellationToken ct = default)
    {
        this.ThrowIfClosed();
        if (this.paused)
        {
            this.paused = false;
            this.SetState(AirPlaySessionState.Streaming);
        }
        return Task.CompletedTask;
    }


    public async Task Flush(CancellationToken ct = default)
    {
        this.ThrowIfClosed();
        this.ring.Clear();
        await this.transport.Flush(ct).ConfigureAwait(false);
    }


    public async Task StartSystemAudio(CancellationToken ct = default)
    {
        this.ThrowIfClosed();
        if (!this.platform.SenderCapabilities.HasFlag(AirPlaySenderCapabilities.SystemAudioCapture))
            throw new AirPlayNotSupportedException("This platform cannot capture the device's audio - see AirPlaySenderCapabilities.SystemAudioCapture");

        await this.captureLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (this.capture != null)
                return;

            var capture = this.platform.CreateSystemAudioCapture()
                ?? throw new AirPlayNotSupportedException("This device cannot capture its audio");

            capture.Ended += this.OnCaptureEnded;
            this.ring.Clear();
            try
            {
                await capture.Start(pcm => this.ring.WriteOverwrite(pcm), ct).ConfigureAwait(false);
            }
            catch
            {
                capture.Ended -= this.OnCaptureEnded;
                await capture.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            // Close doesn't take captureLock (Start can wait seconds on a consent dialog), so it may have run while
            // Start was pending: publish the capture, then check. Close sets disposed before it takes the capture,
            // so one side or the other always sees it - and the exchange in StopCaptureCore stops it once.
            Interlocked.Exchange(ref this.capture, capture);
            if (Volatile.Read(ref this.disposed) == 1)
            {
                await this.StopCaptureCore().ConfigureAwait(false);
                throw new AirPlayException($"The session to '{this.Device.Name}' closed while system audio capture was starting");
            }
            this.logger.LogInformation("Streaming system audio to '{Device}'", this.Device.Name);
        }
        finally
        {
            this.captureLock.Release();
        }
    }


    public async Task StopSystemAudio(CancellationToken ct = default)
    {
        await this.captureLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await this.StopCaptureCore().ConfigureAwait(false);
        }
        finally
        {
            this.captureLock.Release();
        }
    }


    async Task StopCaptureCore()
    {
        var capture = Interlocked.Exchange(ref this.capture, null);
        if (capture == null)
            return;

        capture.Ended -= this.OnCaptureEnded;
        try
        {
            await capture.Stop().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            this.logger.LogDebug(ex, "Stopping system audio capture failed");
        }
        await capture.DisposeAsync().ConfigureAwait(false);
        this.ring.Clear();
    }


    void OnCaptureEnded(object? sender, Exception? ex)
    {
        this.logger.LogInformation(ex, "System audio capture ended on its own");
        // never block the capture's own thread waiting on its Stop
        _ = Task.Run(() => this.StopSystemAudio());
    }


    internal void RaiseRemoteCommand(AirPlayRemoteCommand command)
    {
        try
        {
            this.RemoteCommand?.Invoke(this, command);
        }
        catch (Exception ex)
        {
            this.logger.LogWarning(ex, "A RemoteCommand handler threw");
        }
    }


    void PumpLoop()
    {
        var packet = new byte[PacketBytes];
        var clock = Stopwatch.StartNew();
        long sent = 0;
        var packetsPerSecond = RtpAudioSender.SampleRate / (double)RtpAudioSender.FramesPerPacket;

        try
        {
            while (this.running)
            {
                if (this.paused)
                {
                    Thread.Sleep(10);
                    clock.Restart();
                    sent = 0;
                }
                else
                {
                    // send everything that is due, a little ahead so scheduler jitter never starves the receiver
                    var due = (long)((clock.Elapsed.TotalSeconds + 0.05) * packetsPerSecond);
                    while (sent < due && this.running && !this.paused)
                    {
                        if (!this.ring.TryReadExact(packet))
                        {
                            var partial = this.ring.ReadAvailable(packet);
                            packet.AsSpan(partial).Clear();
                        }
                        this.transport.SendAudio(packet);
                        sent++;
                    }
                    Thread.Sleep(4);
                }
            }
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "The AirPlay pump for '{Device}' failed", this.Device.Name);
            _ = this.Close(AirPlaySessionState.Faulted);
        }
    }


    void OnTransportClosed(object? sender, Exception? ex)
        => _ = this.Close(ex == null ? AirPlaySessionState.Disconnected : AirPlaySessionState.Faulted);


    void SetState(AirPlaySessionState state)
    {
        if (this.State == state)
            return;

        this.State = state;
        try
        {
            this.StateChanged?.Invoke(this, state);
        }
        catch (Exception ex)
        {
            this.logger.LogWarning(ex, "A StateChanged handler threw");
        }
    }


    void ThrowIfClosed()
    {
        if (this.State is AirPlaySessionState.Disconnected or AirPlaySessionState.Faulted)
            throw new AirPlayException($"The session to '{this.Device.Name}' is closed");
    }


    async Task Close(AirPlaySessionState finalState)
    {
        if (Interlocked.Exchange(ref this.disposed, 1) == 1)
            return;

        this.running = false;
        this.transport.Closed -= this.OnTransportClosed;
        await this.StopCaptureCore().ConfigureAwait(false);

        if (Thread.CurrentThread != this.pump)
            this.pump.Join(TimeSpan.FromSeconds(1));

        await this.transport.DisposeAsync().ConfigureAwait(false);
        this.backgroundWork.Dispose();
        this.ring.Clear();
        this.SetState(finalState);
        this.onClosed(this);
    }


    public async ValueTask DisposeAsync() => await this.Close(AirPlaySessionState.Disconnected).ConfigureAwait(false);
}
