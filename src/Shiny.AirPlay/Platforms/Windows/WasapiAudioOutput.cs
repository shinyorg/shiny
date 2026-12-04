using Microsoft.Extensions.Logging;
using Shiny.AirPlay.Infrastructure;

namespace Shiny.AirPlay;


/// <summary>
/// Shared-mode WASAPI render on the default console output.
/// </summary>
/// <remarks>
/// All COM objects live on one dedicated MTA render thread, so it does not matter which thread (or apartment) calls
/// <see cref="Start"/>, <see cref="Write"/> or <see cref="Flush"/>. <see cref="Write"/> copies into a small ring
/// (<see cref="RingMilliseconds"/>) and blocks while it is full; the render thread drains it into the 100 ms device
/// buffer as the device frees space - that is what paces the receiver's playout thread. When no device can be opened
/// (none present, device unplugged) the ring is drained at real-time rate and discarded, so the playout thread keeps
/// its pace, and the device is retried every second.
/// </remarks>
internal sealed class WasapiAudioOutput(ILogger logger) : IAudioOutput
{
    const long DeviceBufferDuration = 1_000_000; // REFERENCE_TIME, 100 ns units: 100 ms
    const int RingMilliseconds = 40;
    const int PollMilliseconds = 5;
    const int ReopenDelayMilliseconds = 1000;

    readonly object gate = new();
    byte[] ring = [];
    int ringRead;
    int ringCount;

    AirPlayAudioFormat format = AirPlayAudioFormat.Default;
    Thread? thread;
    volatile bool running;
    volatile bool flushRequested;
    volatile float gain = 1f;
    bool openFailureLogged; // render thread only


    public void Start(AirPlayAudioFormat format)
    {
        if (format.BitsPerSample != 16)
            throw new ArgumentException("The WASAPI output takes 16-bit PCM only", nameof(format));

        if (format.Channels < 1 || format.SampleRate < 1)
            throw new ArgumentException("Invalid audio format", nameof(format));

        this.Stop();

        var frames = Math.Max(1, format.SampleRate * RingMilliseconds / 1000);
        lock (this.gate)
        {
            this.format = format;
            this.ring = new byte[frames * format.BytesPerFrame];
            this.ringRead = 0;
            this.ringCount = 0;
            this.flushRequested = false;
            this.running = true;
        }

        this.thread = new Thread(this.RenderLoop)
        {
            IsBackground = true,
            Name = "Shiny.AirPlay WASAPI output",
            Priority = ThreadPriority.AboveNormal
        };
        this.thread.Start();
    }


    public void Write(ReadOnlySpan<byte> pcm)
    {
        var offset = 0;
        lock (this.gate)
        {
            while (offset < pcm.Length && this.running)
            {
                var free = this.ring.Length - this.ringCount;
                if (free == 0)
                {
                    Monitor.Wait(this.gate, 50);
                }
                else
                {
                    var writePos = (this.ringRead + this.ringCount) % this.ring.Length;
                    var count = Math.Min(Math.Min(free, pcm.Length - offset), this.ring.Length - writePos);
                    pcm.Slice(offset, count).CopyTo(this.ring.AsSpan(writePos, count));
                    this.ringCount += count;
                    offset += count;
                }
            }
        }
    }


    public void SetVolume(double volume) => this.gain = (float)Math.Clamp(volume, 0, 1);


    public void Flush()
    {
        lock (this.gate)
        {
            this.ringRead = 0;
            this.ringCount = 0;
            this.flushRequested = true;
            Monitor.PulseAll(this.gate);
        }
    }


    public void Stop()
    {
        lock (this.gate)
        {
            this.running = false;
            Monitor.PulseAll(this.gate);
        }

        var t = this.thread;
        this.thread = null;
        if (t != null && t != Thread.CurrentThread)
            t.Join();
    }


    public void Dispose() => this.Stop();


    /// <summary>Takes up to <paramref name="destination"/>.Length bytes (whole frames) out of the ring.</summary>
    int ReadRing(Span<byte> destination)
    {
        lock (this.gate)
        {
            var frameBytes = this.format.BytesPerFrame;
            var total = Math.Min(destination.Length, this.ringCount);
            total -= total % frameBytes;

            var copied = 0;
            while (copied < total)
            {
                var count = Math.Min(total - copied, this.ring.Length - this.ringRead);
                this.ring.AsSpan(this.ringRead, count).CopyTo(destination.Slice(copied));
                this.ringRead = (this.ringRead + count) % this.ring.Length;
                this.ringCount -= count;
                copied += count;
            }

            if (copied > 0)
                Monitor.PulseAll(this.gate);

            return copied;
        }
    }


    /// <summary>Drops up to <paramref name="bytes"/> (whole frames) from the ring - used while there is no device.</summary>
    void DiscardRing(long bytes)
    {
        lock (this.gate)
        {
            var frameBytes = this.format.BytesPerFrame;
            var count = (int)Math.Min(bytes, this.ringCount);
            count -= count % frameBytes;
            if (count > 0)
            {
                this.ringRead = (this.ringRead + count) % this.ring.Length;
                this.ringCount -= count;
                Monitor.PulseAll(this.gate);
            }
        }
    }


    void RenderLoop()
    {
        var coInit = CoreAudio.CoInitializeEx(0, CoreAudio.COINIT_MULTITHREADED);
        RenderSession? session = null;
        var nextOpen = 0L;
        var lastDiscard = Environment.TickCount64;
        ReadRingDelegate readRing = this.ReadRing; // one delegate for the thread's lifetime, not one per pump
        try
        {
            while (this.running)
            {
                var now = Environment.TickCount64;
                if (session == null && now >= nextOpen)
                {
                    session = this.TryOpen();
                    nextOpen = now + ReopenDelayMilliseconds;
                    lastDiscard = now;
                }

                if (session == null)
                {
                    // no device: consume at real-time rate so Write keeps pacing the playout thread
                    this.flushRequested = false;
                    this.DiscardRing((now - lastDiscard) * this.format.BytesPerSecond / 1000);
                    lastDiscard = now;
                    Thread.Sleep(10);
                }
                else
                {
                    try
                    {
                        if (this.flushRequested)
                        {
                            this.flushRequested = false;
                            session.Flush();
                        }
                        session.Pump(readRing, this.gain);
                        Thread.Sleep(PollMilliseconds);
                    }
                    catch (Exception ex)
                    {
                        if (ex is WasapiException { IsDeviceGone: true })
                            WindowsAirPlayLog.OutputDeviceGone(logger, ex);
                        else
                            WindowsAirPlayLog.OutputFailed(logger, ex);

                        session.Dispose();
                        session = null;
                        nextOpen = Environment.TickCount64; // reopen on the new default device straight away
                        lastDiscard = nextOpen;
                    }
                }
            }
        }
        finally
        {
            session?.Dispose();
            if (coInit >= 0)
                CoreAudio.CoUninitialize();
        }
    }


    RenderSession? TryOpen()
    {
        try
        {
            var session = RenderSession.Open(this.format, logger);
            this.openFailureLogged = false;
            return session;
        }
        catch (Exception ex)
        {
            // retried every second - log the first failure of a run, not every retry
            if (!this.openFailureLogged)
                WindowsAirPlayLog.OutputOpenFailed(logger, ex);

            this.openFailureLogged = true;
            return null;
        }
    }


    /// <summary>One opened device. Created, used and disposed on the render thread only.</summary>
    sealed unsafe class RenderSession : IDisposable
    {
        readonly AirPlayAudioFormat input;
        readonly IMMDeviceEnumerator enumerator;
        readonly IMMDevice device;
        IAudioClient? client;
        IAudioRenderClient? render;
        uint bufferFrames;

        // null when the engine converts (AUTOCONVERTPCM); otherwise we convert s16 -> the mix format ourselves
        WasapiFormat? mixFormat;
        StereoResampler? resampler;
        byte[] inputBytes = [];
        float[] inputFloats = [];
        float[] stereo = [];
        float[] resampled = [];


        RenderSession(AirPlayAudioFormat input, IMMDeviceEnumerator enumerator, IMMDevice device)
        {
            this.input = input;
            this.enumerator = enumerator;
            this.device = device;
        }


        public static RenderSession Open(AirPlayAudioFormat input, ILogger logger)
        {
            var enumerator = CoreAudio.CreateDeviceEnumerator();
            IMMDevice device;
            try
            {
                device = CoreAudio.GetDefaultRenderDevice(enumerator);
            }
            catch
            {
                CoreAudio.Release(enumerator);
                throw;
            }

            var session = new RenderSession(input, enumerator, device);
            try
            {
                session.Initialize(logger);
                return session;
            }
            catch
            {
                session.Dispose();
                throw;
            }
        }


        void Initialize(ILogger logger)
        {
            this.client = CoreAudio.ActivateAudioClient(this.device);

            var pcm = new WaveFormatEx
            {
                FormatTag = CoreAudio.WAVE_FORMAT_PCM,
                Channels = (ushort)this.input.Channels,
                SamplesPerSec = (uint)this.input.SampleRate,
                AvgBytesPerSec = (uint)this.input.BytesPerSecond,
                BlockAlign = (ushort)this.input.BytesPerFrame,
                BitsPerSample = 16,
                Size = 0
            };
            var hr = this.client.Initialize(
                CoreAudio.AUDCLNT_SHAREMODE_SHARED,
                CoreAudio.AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | CoreAudio.AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY | CoreAudio.AUDCLNT_STREAMFLAGS_NOPERSIST,
                DeviceBufferDuration,
                0,
                &pcm,
                null
            );

            if (hr < 0)
            {
                if (CoreAudio.IsDeviceGone(hr))
                    CoreAudio.ThrowIfFailed(hr, "IAudioClient.Initialize");

                WindowsAirPlayLog.OutputAutoConvertRefused(logger, this.input.SampleRate, hr);
                this.InitializeWithMixFormat();
            }

            uint frames = 0;
            CoreAudio.ThrowIfFailed(this.client.GetBufferSize(&frames), "IAudioClient.GetBufferSize");
            this.bufferFrames = frames;
            this.render = CoreAudio.GetService<IAudioRenderClient>(this.client, CoreAudio.IID_IAudioRenderClient);

            CoreAudio.ThrowIfFailed(this.client.Start(), "IAudioClient.Start");

            var mix = this.mixFormat;
            WindowsAirPlayLog.OutputOpened(
                logger,
                mix?.SampleRate ?? this.input.SampleRate,
                mix?.Channels ?? this.input.Channels,
                mix?.SampleType ?? WasapiSampleType.Int16,
                this.bufferFrames,
                mix == null
            );
        }


        void InitializeWithMixFormat()
        {
            // a client whose Initialize failed is not reused - activate a fresh one
            CoreAudio.Release(this.client);
            this.client = null;
            this.client = CoreAudio.ActivateAudioClient(this.device);

            WaveFormatEx* mix = null;
            CoreAudio.ThrowIfFailed(this.client.GetMixFormat(&mix), "IAudioClient.GetMixFormat");
            try
            {
                this.mixFormat = WasapiFormat.From(mix);
                CoreAudio.ThrowIfFailed(
                    this.client.Initialize(
                        CoreAudio.AUDCLNT_SHAREMODE_SHARED,
                        CoreAudio.AUDCLNT_STREAMFLAGS_NOPERSIST,
                        DeviceBufferDuration,
                        0,
                        mix,
                        null
                    ),
                    "IAudioClient.Initialize(mix format)"
                );
            }
            finally
            {
                System.Runtime.InteropServices.Marshal.FreeCoTaskMem((nint)mix);
            }
            this.resampler = new StereoResampler(this.input.SampleRate, this.mixFormat.Value.SampleRate);
        }


        public void Pump(ReadRingDelegate readRing, float gain)
        {
            uint padding = 0;
            CoreAudio.ThrowIfFailed(this.client!.GetCurrentPadding(&padding), "IAudioClient.GetCurrentPadding");
            var free = (int)(this.bufferFrames - padding);
            if (free <= 0)
                return;

            if (this.mixFormat is { } mix)
                this.PumpConverted(readRing, gain, free, mix);
            else
                this.PumpDirect(readRing, gain, free);
        }


        void PumpDirect(ReadRingDelegate readRing, float gain, int free)
        {
            var frameBytes = this.input.BytesPerFrame;
            EnsureSize(ref this.inputBytes, free * frameBytes);

            var bytes = readRing(this.inputBytes.AsSpan(0, free * frameBytes));
            var frames = bytes / frameBytes;
            if (frames == 0)
                return;

            byte* data = null;
            CoreAudio.ThrowIfFailed(this.render!.GetBuffer((uint)frames, &data), "IAudioRenderClient.GetBuffer");
            var destination = new Span<byte>(data, bytes);
            this.inputBytes.AsSpan(0, bytes).CopyTo(destination);
            AudioConvert.ApplyGain(destination, gain);
            CoreAudio.ThrowIfFailed(this.render.ReleaseBuffer((uint)frames, 0), "IAudioRenderClient.ReleaseBuffer");
        }


        void PumpConverted(ReadRingDelegate readRing, float gain, int free, WasapiFormat mix)
        {
            var resampler = this.resampler!;

            // the most input frames whose resampled output is guaranteed to fit in the free device space
            var inFrames = (int)((free - 3L) * this.input.SampleRate / mix.SampleRate);
            while (inFrames > 0 && resampler.MaxOutputFrames(inFrames) > free)
                inFrames--;

            if (inFrames <= 0)
                return;

            var inChannels = this.input.Channels;
            var frameBytes = this.input.BytesPerFrame;
            EnsureSize(ref this.inputBytes, inFrames * frameBytes);
            var bytes = readRing(this.inputBytes.AsSpan(0, inFrames * frameBytes));
            var frames = bytes / frameBytes;
            if (frames == 0)
                return;

            EnsureSize(ref this.inputFloats, frames * inChannels);
            AudioConvert.S16ToFloat(this.inputBytes.AsSpan(0, bytes), this.inputFloats);

            ReadOnlySpan<float> stereoIn = this.inputFloats.AsSpan(0, frames * inChannels);
            if (inChannels != 2)
            {
                EnsureSize(ref this.stereo, frames * 2);
                var n = AudioConvert.ToStereo(stereoIn, inChannels, this.stereo);
                stereoIn = this.stereo.AsSpan(0, n);
            }

            EnsureSize(ref this.resampled, resampler.MaxOutputFrames(frames) * 2);
            var outFloats = resampler.Process(stereoIn, this.resampled);
            var outFrames = outFloats / 2;
            if (outFrames == 0)
                return;

            byte* data = null;
            CoreAudio.ThrowIfFailed(this.render!.GetBuffer((uint)outFrames, &data), "IAudioRenderClient.GetBuffer");
            mix.FromStereoFloat(this.resampled.AsSpan(0, outFloats), outFrames, gain, data);
            CoreAudio.ThrowIfFailed(this.render.ReleaseBuffer((uint)outFrames, 0), "IAudioRenderClient.ReleaseBuffer");
        }


        public void Flush()
        {
            var client = this.client!;
            CoreAudio.ThrowIfFailed(client.Stop(), "IAudioClient.Stop");
            CoreAudio.ThrowIfFailed(client.Reset(), "IAudioClient.Reset");
            CoreAudio.ThrowIfFailed(client.Start(), "IAudioClient.Start");

            if (this.mixFormat is { } mix)
                this.resampler = new StereoResampler(this.input.SampleRate, mix.SampleRate);
        }


        public void Dispose()
        {
            // the device may already be gone - ignore the HRESULT
            this.client?.Stop();
            CoreAudio.Release(this.render);
            CoreAudio.Release(this.client);
            CoreAudio.Release(this.device);
            CoreAudio.Release(this.enumerator);
            this.render = null;
            this.client = null;
        }


        static void EnsureSize<T>(ref T[] array, int length)
        {
            if (array.Length < length)
                array = new T[length];
        }
    }


    delegate int ReadRingDelegate(Span<byte> destination);
}
