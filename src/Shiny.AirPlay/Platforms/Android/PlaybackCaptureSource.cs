using System.Runtime.Versioning;
using Android.Content;
using Android.Media;
using Android.Media.Projection;
using Android.OS;
using Microsoft.Extensions.Logging;
using Shiny.AirPlay.Infrastructure;

namespace Shiny.AirPlay;


/// <summary>
/// System audio for the sender: AudioPlaybackCapture over a MediaProjection (Android 10+).
/// </summary>
/// <remarks>
/// <para>The order is fixed by Android 14: consent, then the foreground service with the mediaProjection type,
/// then <c>getMediaProjection</c>, then the AudioRecord.</para>
/// <para>Only audio other apps allow to be captured arrives - usages media, game and unknown, from apps that did
/// not opt out with <c>allowAudioPlaybackCapture=false</c>. Calls, notifications and alarms never do.</para>
/// </remarks>
[SupportedOSPlatform("android29.0")]
internal sealed class PlaybackCaptureSource : ISystemAudioCapture
{
    const int TargetRate = 44_100;
    const int FallbackRate = 48_000;
    const int ChunkMilliseconds = 20;

    readonly AndroidAirPlayPlatform owner;
    readonly ILogger logger;
    readonly object sync = new();

    MediaProjection? projection;
    ProjectionCallback? callback;
    AudioRecord? record;
    Thread? pumpThread;
    IDisposable? backgroundWork;
    Action<ReadOnlySpan<byte>>? onPcm;
    volatile bool running;
    int torndown = 1;

    // conversion state, only used when the AudioRecord did not take 44.1 kHz stereo
    StereoResampler? resampler;
    int channels;
    float[] samples = [];
    float[] stereo = [];
    float[] resampled = [];
    byte[] converted = [];


    public PlaybackCaptureSource(AndroidAirPlayPlatform owner, ILogger logger)
    {
        this.owner = owner;
        this.logger = logger;
    }


    public event EventHandler<Exception?>? Ended;


    public async Task Start(Action<ReadOnlySpan<byte>> onPcm, CancellationToken ct)
    {
        if (Interlocked.CompareExchange(ref this.torndown, 0, 1) == 0)
            throw new InvalidOperationException("The system audio capture is already started");

        try
        {
            var activity = this.owner.Platform.CurrentActivity
                ?? throw new AirPlayPermissionException("System audio capture needs an activity in the foreground to show the MediaProjection consent dialog");

            var consent = await AirPlayProjectionPermissionActivity
                .Request(this.owner.Platform, activity, ct)
                .ConfigureAwait(false);

            if (!consent.Granted || consent.Data == null)
            {
                this.logger.ProjectionConsentDeclined();
                throw new AirPlayPermissionException("The user declined to share this device's audio");
            }

            // must be in place before getMediaProjection on Android 14+, and may only be claimed after consent
            this.backgroundWork = await this.owner
                .BeginBackgroundWorkAsync(AirPlayBackgroundWork.SystemAudioCapture, ct)
                .ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();
            if (Volatile.Read(ref this.torndown) == 1)
                throw new System.OperationCanceledException("The system audio capture was stopped while it was starting");

            this.onPcm = onPcm;
            this.OpenCapture(consent);
        }
        catch (Java.Lang.SecurityException ex)
        {
            this.Teardown();
            this.ReleaseBackgroundWork();
            throw new AirPlayPermissionException("Android refused the system audio capture. Check RECORD_AUDIO and FOREGROUND_SERVICE_MEDIA_PROJECTION", ex);
        }
        catch
        {
            // a Stop during the start already tore down, before the background work handle existed
            this.Teardown();
            this.ReleaseBackgroundWork();
            throw;
        }
    }


    void OpenCapture(AirPlayProjectionConsent consent)
    {
        var manager = this.owner.Platform.AppContext.GetSystemService(Context.MediaProjectionService) as MediaProjectionManager
            ?? throw new AirPlayNotSupportedException("This device has no MediaProjection service");

        lock (this.sync)
        {
            this.projection = manager.GetMediaProjection(consent.ResultCode, consent.Data!)
                ?? throw new AirPlayPermissionException("Android did not hand over a MediaProjection for the consent given");

            // required before using the projection on Android 14+, and how a revoke from the status bar reaches us
            this.callback = new ProjectionCallback(this);
            this.projection.RegisterCallback(this.callback, new Handler(Looper.MainLooper!));

            this.record = this.CreateRecord(this.projection);
            var rate = this.record.SampleRate;
            this.channels = Math.Max(1, this.record.ChannelCount);
            var chunkBytes = rate * ChunkMilliseconds / 1000 * this.channels * 2;
            this.PrepareConversion(rate, chunkBytes);

            this.record.StartRecording();
            if (this.record.RecordingState != RecordState.Recording)
                throw new AirPlayException("The playback capture AudioRecord did not start recording");

            this.running = true;
            this.pumpThread = new Thread(() => this.Pump(chunkBytes))
            {
                IsBackground = true,
                Name = "shiny-airplay-capture",
                Priority = System.Threading.ThreadPriority.AboveNormal
            };
            this.pumpThread.Start();

            this.logger.CaptureStarted(rate, this.channels);
        }
    }


    AudioRecord CreateRecord(MediaProjection mediaProjection)
    {
        var config = new AudioPlaybackCaptureConfiguration.Builder(mediaProjection)
            .AddMatchingUsage(AudioUsageKind.Media)!
            .AddMatchingUsage(AudioUsageKind.Game)!
            .AddMatchingUsage(AudioUsageKind.Unknown)!
            .Build()!;

        // 44.1 kHz is what AirPlay carries; some devices only capture at the mixer's 48 kHz, which is resampled
        return this.TryCreateRecord(config, TargetRate)
            ?? this.TryCreateRecord(config, FallbackRate)
            ?? throw new AirPlayException("This device would not open playback capture at 44.1 or 48 kHz stereo");
    }


    AudioRecord? TryCreateRecord(AudioPlaybackCaptureConfiguration config, int rate)
    {
        var minimum = AudioRecord.GetMinBufferSize(rate, ChannelIn.Stereo, Encoding.Pcm16bit);
        if (minimum <= 0)
        {
            this.logger.CaptureFormatRefused(rate, null);
            return null;
        }

        // CHANNEL_IN_STEREO and CHANNEL_OUT_STEREO are the same bits (0xC); the builder's mask is typed as ChannelOut
        var format = new AudioFormat.Builder()
            .SetEncoding(Encoding.Pcm16bit)!
            .SetSampleRate(rate)!
            .SetChannelMask((ChannelOut)(int)ChannelIn.Stereo)!
            .Build()!;

        var bufferSize = Math.Max(minimum * 2, rate * 4 / 10);   // >= 100 ms of 16-bit stereo
        AudioRecord? created = null;
        try
        {
            created = new AudioRecord.Builder()
                .SetAudioPlaybackCaptureConfig(config)!
                .SetAudioFormat(format)!
                .SetBufferSizeInBytes(bufferSize)!
                .Build();
        }
        catch (Java.Lang.UnsupportedOperationException ex)
        {
            this.logger.CaptureFormatRefused(rate, ex);
        }
        catch (Java.Lang.IllegalArgumentException ex)
        {
            this.logger.CaptureFormatRefused(rate, ex);
        }

        if (created != null && created.State != State.Initialized)
        {
            this.logger.CaptureFormatRefused(rate, null);
            created.Release();
            created.Dispose();
            created = null;
        }
        return created;
    }


    void PrepareConversion(int rate, int chunkBytes)
    {
        if (rate == TargetRate && this.channels == 2)
        {
            this.resampler = null;
            return;
        }

        var sampleCount = chunkBytes / 2;
        var frames = sampleCount / this.channels;
        this.resampler = new StereoResampler(rate, TargetRate);
        this.samples = new float[sampleCount];
        this.stereo = new float[frames * 2];
        this.resampled = new float[this.resampler.MaxOutputFrames(frames) * 2];
        this.converted = new byte[this.resampled.Length * 2];
    }


    void Pump(int chunkBytes)
    {
        var buffer = new byte[chunkBytes];
        var current = this.record;
        try
        {
            while (this.running && current != null)
            {
                var read = current.Read(buffer, 0, buffer.Length);
                if (read > 0)
                {
                    this.Deliver(buffer.AsSpan(0, read));
                }
                else if (read < 0 && this.running)
                {
                    this.logger.CaptureReadFailed(read);
                    this.EndFromSystem(new AirPlayException($"System audio capture stopped - AudioRecord.read returned {read}"));
                }
            }
        }
        catch (Exception ex) when (this.running)
        {
            this.logger.CaptureFailed(ex);
            this.EndFromSystem(ex);
        }
        catch (Exception)
        {
            // the record was released by Stop while a read was in flight
        }
    }


    void Deliver(ReadOnlySpan<byte> pcm)
    {
        var callback = this.onPcm;
        if (callback == null)
            return;

        if (this.resampler == null)
        {
            callback(pcm);
            return;
        }

        var count = pcm.Length / 2;
        AudioConvert.S16ToFloat(pcm, this.samples);
        var stereoCount = AudioConvert.ToStereo(this.samples.AsSpan(0, count), this.channels, this.stereo);
        var outCount = this.resampler.Process(this.stereo.AsSpan(0, stereoCount), this.resampled);
        var bytes = AudioConvert.FloatToS16(this.resampled.AsSpan(0, outCount), this.converted);
        callback(this.converted.AsSpan(0, bytes));
    }


    public Task Stop() => Task.Run(this.Teardown);


    public ValueTask DisposeAsync() => new(this.Stop());


    void OnProjectionStopped()
    {
        // our own Teardown stops the projection too - only an onStop we did not cause is the system ending it
        if (this.running)
        {
            this.logger.CaptureEndedBySystem();
            this.EndFromSystem(null);
        }
    }


    void EndFromSystem(Exception? exception)
    {
        if (!this.running)
            return;

        this.running = false;

        // off the capture thread and the main thread - Teardown joins the capture thread
        _ = Task.Run(() =>
        {
            this.Teardown();
            this.Ended?.Invoke(this, exception);
        });
    }


    void Teardown()
    {
        if (Interlocked.Exchange(ref this.torndown, 1) == 1)
            return;

        this.running = false;
        this.onPcm = null;

        lock (this.sync)
        {
            // stopping the record unblocks a read in flight
            this.Release(() => this.record?.Stop());

            var thread = this.pumpThread;
            this.pumpThread = null;
            if (thread != null && thread != Thread.CurrentThread)
                thread.Join(TimeSpan.FromSeconds(2));

            var currentRecord = this.record;
            this.record = null;
            if (currentRecord != null)
            {
                this.Release(currentRecord.Release);
                currentRecord.Dispose();
            }

            var currentProjection = this.projection;
            this.projection = null;
            if (currentProjection != null)
            {
                var currentCallback = this.callback;
                if (currentCallback != null)
                    this.Release(() => currentProjection.UnregisterCallback(currentCallback));

                this.Release(currentProjection.Stop);
                currentProjection.Dispose();
            }
            this.callback = null;
        }

        this.ReleaseBackgroundWork();
    }


    void ReleaseBackgroundWork() => Interlocked.Exchange(ref this.backgroundWork, null)?.Dispose();


    void Release(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            this.logger.CaptureReleaseFailed(ex);
        }
    }


    sealed class ProjectionCallback(PlaybackCaptureSource owner) : MediaProjection.Callback
    {
        public override void OnStop() => owner.OnProjectionStopped();
    }
}
