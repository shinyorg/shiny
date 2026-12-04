using System.Runtime.Versioning;
using AudioToolbox;
using CoreFoundation;
using CoreMedia;
using Foundation;
using Microsoft.Extensions.Logging;
using ScreenCaptureKit;
using Shiny.AirPlay.Infrastructure;

namespace Shiny.AirPlay;


/// <summary>
/// Captures everything the Mac plays (minus this app) through ScreenCaptureKit's audio output, as 44.1 kHz
/// stereo s16le.
/// </summary>
/// <remarks>
/// ScreenCaptureKit has no audio-only stream: a display filter and a (tiny, once a second) video configuration are
/// required, but only an audio output is added, so no frames are ever handed to managed code. Audio arrives as
/// float32, normally one buffer per channel (non-interleaved), at the requested 44.1 kHz; interleaved buffers and
/// other rates are handled too (the latter through <see cref="StereoResampler"/>).
/// </remarks>
[SupportedOSPlatform("macos13.0")]
internal sealed class ScreenCaptureAudioSource(ILogger logger) : ISystemAudioCapture
{
    const int OutputRate = 44100;

    readonly object sync = new();
    readonly DispatchQueue queue = new("shiny.airplay.systemaudio");
    SCStream? stream;
    StreamCallbacks? callbacks;
    Action<ReadOnlySpan<byte>>? onPcm;
    StereoResampler? resampler;
    float[] planar = [];
    float[] stereo = [];
    float[] resampled = [];
    byte[] pcm = [];
    bool loggedUnsupported;
    bool stopping;


    public event EventHandler<Exception?>? Ended;


    public async Task Start(Action<ReadOnlySpan<byte>> onPcm, CancellationToken ct)
    {
        if (this.stream != null)
            throw new InvalidOperationException("System audio capture is already running");

        if (!CoreGraphicsScreenCapture.Preflight())
            throw new AirPlayPermissionException("Capturing system audio needs the Screen Recording permission. Call RequestAccess(systemAudio: true), approve the app in System Settings > Privacy & Security > Screen & System Audio Recording, then relaunch it");

        var content = await GetShareableContent().ConfigureAwait(false);
        var display = content.Displays.FirstOrDefault()
            ?? throw new AirPlayException("macOS reported no displays, which ScreenCaptureKit needs even for audio-only capture");

        var filter = new SCContentFilter(display, Array.Empty<SCWindow>(), SCContentFilterOption.Exclude);
        var config = new SCStreamConfiguration
        {
            CapturesAudio = true,
            ExcludesCurrentProcessAudio = true,
            SampleRate = OutputRate,
            ChannelCount = 2,

            // a video configuration is mandatory; keep it as cheap as ScreenCaptureKit allows
            Width = 2,
            Height = 2,
            MinimumFrameInterval = new CMTime(1, 1),
            QueueDepth = 1
        };

        this.onPcm = onPcm;
        this.stopping = false;
        this.callbacks = new StreamCallbacks(this);
        this.stream = new SCStream(filter, config, this.callbacks);

        try
        {
            if (!this.stream.AddStreamOutput(this.callbacks, SCStreamOutputType.Audio, this.queue, out var error))
                throw new AirPlayException($"ScreenCaptureKit refused the audio output - {error?.LocalizedDescription ?? "unknown error"}");

            await this.StartCapture(ct).ConfigureAwait(false);
        }
        catch
        {
            this.Teardown();
            throw;
        }
        logger.SystemAudioStarted(OutputRate);
    }


    Task StartCapture(CancellationToken ct)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = ct.Register(() => tcs.TrySetCanceled(ct));
        tcs.Task.ContinueWith(_ => registration.Dispose(), TaskScheduler.Default);

        this.stream!.StartCapture(error =>
        {
            if (error == null)
            {
                tcs.TrySetResult();
                return;
            }

            var code = error.Code;
            tcs.TrySetException(
                code == (long)SCStreamErrorCode.UserDeclined || code == (long)SCStreamErrorCode.MissingEntitlements
                    ? new AirPlayPermissionException($"macOS refused system audio capture - {error.LocalizedDescription}", new NSErrorException(error))
                    : new AirPlayException($"ScreenCaptureKit could not start - {error.LocalizedDescription}", new NSErrorException(error))
            );
        });
        return tcs.Task;
    }


    public Task Stop()
    {
        var current = this.stream;
        if (current == null)
            return Task.CompletedTask;

        this.stopping = true;
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        current.StopCapture(error =>
        {
            if (error != null)
                logger.SystemAudioStopError(error.LocalizedDescription);

            tcs.TrySetResult();
        });
        return tcs.Task.ContinueWith(_ => this.Teardown(), TaskScheduler.Default);
    }


    public async ValueTask DisposeAsync()
    {
        await this.Stop().ConfigureAwait(false);
        this.Teardown();
    }


    void Teardown()
    {
        lock (this.sync)
        {
            this.onPcm = null;
            this.stream?.Dispose();
            this.stream = null;
            this.callbacks?.Dispose();
            this.callbacks = null;
        }
    }


    static async Task<SCShareableContent> GetShareableContent()
    {
        try
        {
            return await SCShareableContent.GetShareableContentAsync(false, true).ConfigureAwait(false);
        }
        catch (NSErrorException ex)
        {
            throw new AirPlayPermissionException(
                "macOS refused to list shareable content, which almost always means the Screen Recording permission is missing. Approve it in System Settings > Privacy & Security, then relaunch the app",
                ex
            );
        }
    }


    void OnStopped(NSError? error)
    {
        if (this.stopping)
            return;

        var exception = error == null ? null : new NSErrorException(error);
        logger.SystemAudioEnded(exception);
        this.Ended?.Invoke(this, exception);
    }


    void OnAudio(CMSampleBuffer buffer)
    {
        lock (this.sync)
        {
            if (this.onPcm == null || !buffer.IsValid)
                return;

            try
            {
                this.Convert(buffer, this.onPcm);
            }
            catch (Exception ex)
            {
                logger.SystemAudioReadFailed(ex.Message);
            }
        }
    }


    unsafe void Convert(CMSampleBuffer buffer, Action<ReadOnlySpan<byte>> sink)
    {
        using var description = buffer.GetAudioFormatDescription();
        var asbd = description?.AudioStreamBasicDescription;
        var frames = (int)buffer.NumSamples;
        if (asbd == null || frames <= 0)
            return;

        var format = asbd.Value;
        var isFloat = (format.FormatFlags & AudioFormatFlags.IsFloat) != 0 && format.BitsPerChannel == 32;
        if (!isFloat)
        {
            if (!this.loggedUnsupported)
            {
                this.loggedUnsupported = true;
                logger.SystemAudioUnsupportedFormat(format.FormatFlags.ToString(), format.BitsPerChannel);
            }
            return;
        }

        var channels = Math.Max(1, format.ChannelsPerFrame);
        var nonInterleaved = (format.FormatFlags & AudioFormatFlags.IsNonInterleaved) != 0;
        var total = frames * channels;
        EnsureSize(ref this.planar, total);
        EnsureSize(ref this.stereo, frames * 2);

        // one AudioBuffer per channel when non-interleaved, else a single buffer holding every channel
        var bufferCount = nonInterleaved ? channels : 1;
        var floatsPerBuffer = nonInterleaved ? frames : total;

        fixed (float* scratch = this.planar)
        {
            using var list = new AudioBuffers(bufferCount);
            for (var i = 0; i < bufferCount; i++)
            {
                list[i] = new AudioBuffer
                {
                    NumberChannels = nonInterleaved ? 1 : channels,
                    DataByteSize = floatsPerBuffer * sizeof(float),
                    Data = (IntPtr)(scratch + i * floatsPerBuffer)
                };
            }

            var status = buffer.CopyPCMDataIntoAudioBufferList(0, frames, list);
            if (status != CMSampleBufferError.None)
            {
                logger.SystemAudioReadFailed(status.ToString());
                return;
            }
        }

        // to interleaved stereo float: left = channel 0, right = channel 1 (mono duplicated, extras dropped)
        var source = this.planar.AsSpan(0, total);
        var stereoSpan = this.stereo.AsSpan(0, frames * 2);
        if (nonInterleaved)
        {
            var left = source.Slice(0, frames);
            var right = channels > 1 ? source.Slice(frames, frames) : left;
            for (var i = 0; i < frames; i++)
            {
                stereoSpan[i * 2] = left[i];
                stereoSpan[i * 2 + 1] = right[i];
            }
        }
        else
        {
            AudioConvert.ToStereo(source, channels, stereoSpan);
        }

        var rate = (int)Math.Round(format.SampleRate);
        ReadOnlySpan<float> output = stereoSpan;
        if (rate != OutputRate && rate > 0)
        {
            if (this.resampler == null || this.resampler.InputRate != rate)
                this.resampler = new StereoResampler(rate, OutputRate);

            EnsureSize(ref this.resampled, this.resampler.MaxOutputFrames(frames) * 2);
            var written = this.resampler.Process(stereoSpan, this.resampled);
            output = this.resampled.AsSpan(0, written);
        }

        EnsureSize(ref this.pcm, output.Length * 2);
        var bytes = AudioConvert.FloatToS16(output, this.pcm);
        sink(this.pcm.AsSpan(0, bytes));
    }


    static void EnsureSize<T>(ref T[] array, int length)
    {
        if (array.Length < length)
            array = new T[length];
    }


    /// <summary>
    /// The stream output and delegate on one NSObject, held strongly here - ScreenCaptureKit holds both weakly.
    /// </summary>
    sealed class StreamCallbacks(ScreenCaptureAudioSource owner) : NSObject, ISCStreamOutput, ISCStreamDelegate
    {
        [Export("stream:didOutputSampleBuffer:ofType:")]
        public void DidOutputSampleBuffer(SCStream stream, CMSampleBuffer sampleBuffer, SCStreamOutputType type)
        {
            try
            {
                if (type == SCStreamOutputType.Audio)
                    owner.OnAudio(sampleBuffer);
            }
            finally
            {
                // drops the wrapper's retain now rather than leaving ~50 buffers a second to the finalizer
                sampleBuffer.Dispose();
            }
        }


        [Export("stream:didStopWithError:")]
        public void DidStop(SCStream stream, NSError error) => owner.OnStopped(error);
    }
}
