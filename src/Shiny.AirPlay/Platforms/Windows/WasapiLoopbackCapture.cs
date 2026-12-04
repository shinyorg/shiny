using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Shiny.AirPlay.Infrastructure;

namespace Shiny.AirPlay;


/// <summary>
/// Shared-mode WASAPI loopback of the default console output, converted to s16le 44.1 kHz stereo.
/// </summary>
/// <remarks>
/// Runs on a dedicated MTA thread that polls GetNextPacketSize every ~10 ms (event-driven loopback only signals
/// reliably on Windows 10 1703+, polling works everywhere). WASAPI loopback delivers no packets while nothing is
/// playing - the AirPlay core fills that gap with silence. If the device goes away the capture reopens on the new
/// default device; if that keeps failing, <see cref="Ended"/> is raised.
/// </remarks>
internal sealed class WasapiLoopbackCapture(ILogger logger) : ISystemAudioCapture
{
    const long CaptureBufferDuration = 2_000_000; // REFERENCE_TIME, 100 ns units: 200 ms
    const int PollMilliseconds = 10;
    const int OutputRate = 44100;
    const int ReopenAttempts = 5;
    const int ReopenDelayMilliseconds = 500;

    Thread? thread;
    CancellationTokenSource? stopping;

    public event EventHandler<Exception?>? Ended;


    public async Task Start(Action<ReadOnlySpan<byte>> onPcm, CancellationToken ct)
    {
        if (this.thread is { IsAlive: true })
            throw new InvalidOperationException("The system audio capture is already running");

        // a token per run, so a thread still winding down from a previous Stop never sees the next Start
        var stopping = new CancellationTokenSource();
        var token = stopping.Token;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        this.stopping = stopping;
        this.thread = new Thread(() => this.CaptureLoop(onPcm, started, token))
        {
            IsBackground = true,
            Name = "Shiny.AirPlay WASAPI loopback",
            Priority = ThreadPriority.AboveNormal
        };
        this.thread.Start();

        try
        {
            await started.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            await this.Stop().ConfigureAwait(false);
            throw;
        }
    }


    public Task Stop()
    {
        this.stopping?.Cancel();
        this.stopping = null;
        var t = this.thread;
        this.thread = null;

        // Ended handlers run on the capture thread and may call Stop - never join yourself
        if (t == null || t == Thread.CurrentThread)
            return Task.CompletedTask;

        return Task.Run(t.Join);
    }


    public async ValueTask DisposeAsync() => await this.Stop().ConfigureAwait(false);


    void CaptureLoop(Action<ReadOnlySpan<byte>> onPcm, TaskCompletionSource started, CancellationToken token)
    {
        var coInit = CoreAudio.CoInitializeEx(0, CoreAudio.COINIT_MULTITHREADED);
        CaptureSession? session = null;
        Exception? endedBy = null;
        try
        {
            try
            {
                session = CaptureSession.Open(logger);
                started.TrySetResult();
            }
            catch (Exception ex)
            {
                started.TrySetException(new AirPlayException("Could not start capturing system audio (WASAPI loopback)", ex));
            }

            while (!token.IsCancellationRequested && session != null)
            {
                try
                {
                    session.Pump(onPcm);
                    Thread.Sleep(PollMilliseconds);
                }
                catch (WasapiException ex) when (ex.IsDeviceGone)
                {
                    WindowsAirPlayLog.CaptureDeviceGone(logger, ex);
                    session.Dispose();
                    session = this.Reopen(token);
                    if (session == null && !token.IsCancellationRequested)
                        endedBy = ex;
                }
                catch (Exception ex)
                {
                    session.Dispose();
                    session = null;
                    endedBy = ex;
                }
            }
        }
        finally
        {
            session?.Dispose();
            if (coInit >= 0)
                CoreAudio.CoUninitialize();
        }

        if (endedBy != null)
        {
            WindowsAirPlayLog.CaptureEnded(logger, endedBy);
            this.Ended?.Invoke(this, endedBy);
        }
    }


    CaptureSession? Reopen(CancellationToken token)
    {
        CaptureSession? session = null;
        var attempt = 0;
        while (session == null && attempt < ReopenAttempts && !token.IsCancellationRequested)
        {
            attempt++;
            Thread.Sleep(ReopenDelayMilliseconds);
            try
            {
                session = CaptureSession.Open(logger);
            }
            catch (Exception ex)
            {
                WindowsAirPlayLog.CaptureReopenFailed(logger, attempt, ex);
            }
        }
        return session;
    }


    /// <summary>One opened loopback stream. Created, used and disposed on the capture thread only.</summary>
    sealed unsafe class CaptureSession : IDisposable
    {
        readonly IMMDeviceEnumerator enumerator;
        readonly IMMDevice device;
        IAudioClient? client;
        IAudioCaptureClient? capture;
        WasapiFormat format;
        StereoResampler resampler = null!;

        float[] deviceFloats = [];
        float[] stereo = [];
        float[] resampled = [];
        byte[] pcm = [];


        CaptureSession(IMMDeviceEnumerator enumerator, IMMDevice device)
        {
            this.enumerator = enumerator;
            this.device = device;
        }


        public static CaptureSession Open(ILogger logger)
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

            var session = new CaptureSession(enumerator, device);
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

            WaveFormatEx* mix = null;
            CoreAudio.ThrowIfFailed(this.client.GetMixFormat(&mix), "IAudioClient.GetMixFormat");
            try
            {
                this.format = WasapiFormat.From(mix);
                CoreAudio.ThrowIfFailed(
                    this.client.Initialize(
                        CoreAudio.AUDCLNT_SHAREMODE_SHARED,
                        CoreAudio.AUDCLNT_STREAMFLAGS_LOOPBACK,
                        CaptureBufferDuration,
                        0,
                        mix,
                        null
                    ),
                    "IAudioClient.Initialize(loopback)"
                );
            }
            finally
            {
                Marshal.FreeCoTaskMem((nint)mix);
            }

            this.resampler = new StereoResampler(this.format.SampleRate, OutputRate);
            this.capture = CoreAudio.GetService<IAudioCaptureClient>(this.client, CoreAudio.IID_IAudioCaptureClient);
            CoreAudio.ThrowIfFailed(this.client.Start(), "IAudioClient.Start");

            WindowsAirPlayLog.CaptureOpened(logger, this.format.SampleRate, this.format.Channels, this.format.SampleType);
        }


        public void Pump(Action<ReadOnlySpan<byte>> onPcm)
        {
            var capture = this.capture!;
            uint packet = 0;
            CoreAudio.ThrowIfFailed(capture.GetNextPacketSize(&packet), "IAudioCaptureClient.GetNextPacketSize");

            while (packet > 0)
            {
                byte* data = null;
                uint frames = 0;
                uint flags = 0;
                CoreAudio.ThrowIfFailed(capture.GetBuffer(&data, &frames, &flags, null, null), "IAudioCaptureClient.GetBuffer");

                var channels = this.format.Channels;
                var samples = (int)frames * channels;
                EnsureSize(ref this.deviceFloats, samples);
                var floats = this.deviceFloats.AsSpan(0, samples);
                if ((flags & CoreAudio.AUDCLNT_BUFFERFLAGS_SILENT) != 0)
                    floats.Clear();
                else
                    this.format.ToFloat(data, (int)frames, floats);

                // release the device buffer before the (comparatively slow) conversion and callback
                CoreAudio.ThrowIfFailed(capture.ReleaseBuffer(frames), "IAudioCaptureClient.ReleaseBuffer");

                if (frames > 0)
                    this.Deliver(floats, channels, onPcm);

                CoreAudio.ThrowIfFailed(capture.GetNextPacketSize(&packet), "IAudioCaptureClient.GetNextPacketSize");
            }
        }


        void Deliver(ReadOnlySpan<float> floats, int channels, Action<ReadOnlySpan<byte>> onPcm)
        {
            var frames = floats.Length / channels;
            ReadOnlySpan<float> stereoIn = floats;
            if (channels != 2)
            {
                EnsureSize(ref this.stereo, frames * 2);
                var n = AudioConvert.ToStereo(floats, channels, this.stereo);
                stereoIn = this.stereo.AsSpan(0, n);
            }

            EnsureSize(ref this.resampled, this.resampler.MaxOutputFrames(frames) * 2);
            var outFloats = this.resampler.Process(stereoIn, this.resampled);
            if (outFloats == 0)
                return;

            EnsureSize(ref this.pcm, outFloats * 2);
            var bytes = AudioConvert.FloatToS16(this.resampled.AsSpan(0, outFloats), this.pcm);
            onPcm(this.pcm.AsSpan(0, bytes));
        }


        public void Dispose()
        {
            // the device may already be gone - ignore the HRESULT
            this.client?.Stop();
            CoreAudio.Release(this.capture);
            CoreAudio.Release(this.client);
            CoreAudio.Release(this.device);
            CoreAudio.Release(this.enumerator);
            this.capture = null;
            this.client = null;
        }


        static void EnsureSize<T>(ref T[] array, int length)
        {
            if (array.Length < length)
                array = new T[length];
        }
    }
}
