using System.Buffers.Binary;
using AVFoundation;
using Foundation;
using Microsoft.Extensions.Logging;
using Shiny.AirPlay.Infrastructure;

namespace Shiny.AirPlay;


/// <summary>
/// The receiver's speaker output on iOS, Mac Catalyst and macOS: an <see cref="AVAudioPlayerNode"/> feeding the
/// engine's main mixer, fed float32 non-interleaved buffers converted from the receiver's s16le.
/// </summary>
/// <remarks>
/// <see cref="Write"/> blocks while more than <see cref="MaxQueuedMilliseconds"/> is scheduled - that is what
/// paces the receiver's playout thread. Each scheduled buffer carries the flush generation it was queued in, so a
/// completion that fires because <see cref="Flush"/> stopped the player does not subtract from the new queue.
/// </remarks>
internal sealed class AvAudioEngineOutput(ILogger logger) : IAudioOutput
{
    const int MaxQueuedMilliseconds = 180;

    readonly object sync = new();
    AVAudioEngine? engine;
    AVAudioPlayerNode? player;
    AVAudioFormat? format;
    NSObject? configObserver;
#if IOS || MACCATALYST
    IDisposable? audioSession;
#endif
    int channels;
    int maxQueuedFrames;
    int queuedFrames;
    int generation;
    bool running;


    public void Start(AirPlayAudioFormat audioFormat)
    {
        if (audioFormat.BitsPerSample != 16)
            throw new AirPlayException($"AvAudioEngineOutput only takes 16-bit PCM, not {audioFormat.BitsPerSample}-bit");

        lock (this.sync)
        {
            if (this.running)
                throw new InvalidOperationException("The audio output is already started");

            this.channels = audioFormat.Channels;
            this.maxQueuedFrames = audioFormat.SampleRate * MaxQueuedMilliseconds / 1000;
            this.queuedFrames = 0;
            this.running = true;
        }

        try
        {
#if IOS || MACCATALYST
            var session = AppleAudioSession.Acquire(logger);
#endif
            var format = new AVAudioFormat(AVAudioCommonFormat.PCMFloat32, audioFormat.SampleRate, (uint)audioFormat.Channels, false);
            var engine = new AVAudioEngine();
            var player = new AVAudioPlayerNode();
            lock (this.sync)
            {
#if IOS || MACCATALYST
                this.audioSession = session;
#endif
                this.format = format;
                this.engine = engine;
                this.player = player;
            }

            engine.AttachNode(player);
            AvAudioCompat.Connect(engine, player, engine.MainMixerNode, format);

            // the engine stops itself when the output device changes (headphones pulled, sample rate change)
            var observer = AVAudioEngine.Notifications.ObserveConfigurationChange(engine, (_, _) => this.OnConfigurationChanged());
            lock (this.sync)
                this.configObserver = observer;

            StartEngine(engine, player);
        }
        catch
        {
            this.Stop();
            throw;
        }
        logger.AudioOutputStarted(audioFormat.SampleRate, audioFormat.Channels);
    }


    public void Write(ReadOnlySpan<byte> pcm)
    {
        var frames = pcm.Length / (this.channels * 2);
        if (frames == 0)
            return;

        int gen;
        AVAudioEngine? engine;
        AVAudioPlayerNode player;
        AVAudioFormat format;
        var restart = false;
        lock (this.sync)
        {
            // wait for room, but never deadlock on a single oversized write into an empty queue
            while (this.running && this.queuedFrames > 0 && this.queuedFrames + frames > this.maxQueuedFrames)
            {
                // a stopped engine (an audio session interruption, a restart that failed after a configuration
                // change) never consumes what is queued - drop it and try to start the engine again
                if (!Monitor.Wait(this.sync, 500) && this.engine is { Running: false })
                {
                    this.generation++;
                    this.queuedFrames = 0;
                    restart = true;
                }
            }

            if (!this.running || this.player == null || this.format is null)
                return;

            this.queuedFrames += frames;
            gen = this.generation;
            engine = this.engine;
            player = this.player;
            format = this.format;
        }

        if (restart && engine != null)
        {
            logger.AudioEngineStoppedRestarting();
            this.Restart(engine, player, format);
        }

        var buffer = new AVAudioPcmBuffer(format, (uint)frames);
        buffer.FrameLength = (uint)frames;
        this.Deinterleave(pcm, frames, buffer);

        try
        {
            player.ScheduleBuffer(buffer, AVAudioPlayerNodeCompletionCallbackType.Consumed, _ =>
            {
                lock (this.sync)
                {
                    if (gen == this.generation)
                        this.queuedFrames = Math.Max(0, this.queuedFrames - frames);

                    Monitor.PulseAll(this.sync);
                }
                buffer.Dispose();
            });
        }
        catch (Exception ex)
        {
            logger.AudioOutputWriteFailed(ex);
            buffer.Dispose();
            lock (this.sync)
            {
                if (gen == this.generation)
                    this.queuedFrames = Math.Max(0, this.queuedFrames - frames);
            }
        }
    }


    unsafe void Deinterleave(ReadOnlySpan<byte> pcm, int frames, AVAudioPcmBuffer buffer)
    {
        // FloatChannelData is float** - one pointer per channel for a non-interleaved format
        var channelData = (float**)buffer.FloatChannelData;
        var channelCount = this.channels;
        for (var ch = 0; ch < channelCount; ch++)
        {
            var dest = channelData[ch];
            for (var i = 0; i < frames; i++)
                dest[i] = BinaryPrimitives.ReadInt16LittleEndian(pcm.Slice((i * channelCount + ch) * 2)) / 32768f;
        }
    }


    public void SetVolume(double volume)
    {
        lock (this.sync)
        {
            if (this.player != null)
                this.player.Volume = (float)Math.Clamp(volume, 0, 1);
        }
    }


    public void Flush()
    {
        AVAudioPlayerNode? player;
        lock (this.sync)
        {
            if (!this.running)
                return;

            this.generation++;
            this.queuedFrames = 0;
            player = this.player;
            Monitor.PulseAll(this.sync);
        }

        if (player == null)
            return;

        // Stop drops every scheduled buffer and fires their completions (with the old generation). Called
        // outside the lock because those completions take it.
        player.Stop();
        AvAudioCompat.Play(player);
    }


    public void Stop()
    {
        AVAudioEngine? engine;
        AVAudioPlayerNode? player;
        AVAudioFormat? format;
        NSObject? observer;
#if IOS || MACCATALYST
        IDisposable? session;
#endif
        lock (this.sync)
        {
            if (!this.running)
                return;

            this.running = false;
            this.generation++;
            this.queuedFrames = 0;

            engine = this.engine;
            player = this.player;
            format = this.format;
            observer = this.configObserver;
            this.engine = null;
            this.player = null;
            this.format = null;
            this.configObserver = null;
#if IOS || MACCATALYST
            session = this.audioSession;
            this.audioSession = null;
#endif
            Monitor.PulseAll(this.sync);
        }

        observer?.Dispose();
        player?.Stop();
        engine?.Stop();
        if (player != null)
            engine?.DetachNode(player);

        player?.Dispose();
        engine?.Dispose();
        format?.Dispose();
#if IOS || MACCATALYST
        session?.Dispose();
#endif
        logger.AudioOutputStopped();
    }


    public void Dispose() => this.Stop();


    static void StartEngine(AVAudioEngine engine, AVAudioPlayerNode player)
    {
        engine.Prepare();
        if (!engine.StartAndReturnError(out var error))
            throw new AirPlayException($"The audio engine would not start - {error?.LocalizedDescription ?? "unknown error"}");

        AvAudioCompat.Play(player);
    }


    void OnConfigurationChanged()
    {
        logger.AudioEngineConfigurationChanged();

        AVAudioEngine? engine;
        AVAudioPlayerNode? player;
        AVAudioFormat? format;
        lock (this.sync)
        {
            if (!this.running)
                return;

            // whatever was scheduled went with the old configuration
            this.generation++;
            this.queuedFrames = 0;
            engine = this.engine;
            player = this.player;
            format = this.format;
            Monitor.PulseAll(this.sync);
        }

        if (engine == null || player == null || format is null)
            return;

        this.Restart(engine, player, format);
    }


    void Restart(AVAudioEngine engine, AVAudioPlayerNode player, AVAudioFormat format)
    {
        try
        {
            player.Stop();
            AvAudioCompat.Connect(engine, player, engine.MainMixerNode, format);
            StartEngine(engine, player);
        }
        catch (Exception ex)
        {
            logger.AudioEngineRestartFailed(ex);
        }
    }
}
