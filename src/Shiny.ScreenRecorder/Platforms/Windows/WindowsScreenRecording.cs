using Microsoft.Extensions.Logging;
using Shiny.ScreenRecorder.Infrastructure;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Media.Core;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;

namespace Shiny.ScreenRecorder;


/// <summary>
/// A live Windows.Graphics.Capture session bridged into a <see cref="MediaStreamSource"/> that
/// <see cref="MediaTranscoder"/> encodes to MP4.
/// </summary>
/// <remarks>
/// <para>The two halves run on opposite schedules and have to be bridged: the frame pool
/// <em>pushes</em> frames as the compositor produces them, while the transcoder <em>pulls</em>
/// samples when its encoder is ready for one. So a sample request that arrives with no frame in
/// hand takes a deferral and is parked until the next frame arrives, and a frame that arrives with
/// nothing waiting for it is dropped. Buffering instead would grow without bound whenever the
/// encoder fell behind, which on a 4K display it eventually does.</para>
/// <para>Pausing simply stops satisfying requests. The transcoder waits, the frames that arrive
/// meanwhile are discarded, and the span they covered is subtracted from every later timestamp -
/// so the output has no frozen stretch in the middle.</para>
/// </remarks>
class WindowsScreenRecording : AbstractScreenRecording
{
    readonly object gate = new();
    readonly GraphicsCaptureItem item;
    readonly VideoDimensions dimensions;
    readonly string outputPath;

    IDirect3DDevice? device;
    Direct3D11CaptureFramePool? framePool;
    GraphicsCaptureSession? session;
    MediaStreamSource? source;
    Stream? output;
    Task? transcode;

    MediaStreamSourceSampleRequest? pendingRequest;
    MediaStreamSourceSampleRequestDeferral? pendingDeferral;

    // in TimeSpan ticks, on the capture's SystemRelativeTime clock
    readonly PauseTimeline timeline = new();
    long startTicks = -1;
    TimeSpan lastTimestamp = TimeSpan.Zero;
    bool ended;

    // Windows.Graphics.Capture only delivers a frame when the screen changes, so the newest one is
    // held and written once more at the stop time - otherwise a static screen's recording would end
    // at its last change, shorter than Elapsed
    Direct3D11CaptureFrame? lastFrame;
    bool tailWritten;


    public WindowsScreenRecording(
        ScreenRecordingRequest request,
        ScreenRecorderCapabilities capabilities,
        string platformReason,
        GraphicsCaptureItem item,
        VideoDimensions dimensions,
        string outputPath,
        ILogger logger
    ) : base(request, capabilities, platformReason, logger)
    {
        this.item = item;
        this.dimensions = dimensions;
        this.outputPath = outputPath;
    }


    protected override string? OutputFilePath => this.outputPath;


    public Task Start(CancellationToken ct)
    {
        this.device = Direct3DInterop.CreateDevice();

        // three buffers: one is always held as the frame repeated at the stop, which leaves two for
        // a pull-driven consumer and keeps the pool's memory down on a large display; the free-threaded pool is required because FrameArrived must not need a
        // DispatcherQueue - there may not be one on the calling thread
        this.framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            this.device,
            DirectXPixelFormat.B8G8R8A8UIntNormalized,
            3,
            this.item.Size
        );

        this.framePool.FrameArrived += this.OnFrameArrived;
        this.item.Closed += this.OnItemClosed;

        this.session = this.framePool.CreateCaptureSession(this.item);
        this.session.IsCursorCaptureEnabled = this.Request.ShowCursor;

        this.source = this.BuildSource();

        if (File.Exists(this.outputPath))
            File.Delete(this.outputPath);

        this.output = File.Create(this.outputPath);

        this.session.StartCapture();
        this.transcode = this.RunTranscode();
        this.BeginClock();

        return Task.CompletedTask;
    }


    MediaStreamSource BuildSource()
    {
        var properties = VideoEncodingProperties.CreateUncompressed(
            MediaEncodingSubtypes.Bgra8,
            (uint)this.item.Size.Width,
            (uint)this.item.Size.Height
        );

        var descriptor = new VideoStreamDescriptor(properties);
        var source = new MediaStreamSource(descriptor)
        {
            // a live source with no buffering: the transcoder must not sit on frames waiting to
            // build a buffer that will never fill, because the screen may not change for minutes
            BufferTime = TimeSpan.Zero,
            IsLive = true
        };

        source.Starting += (_, args) => args.Request.SetActualStartPosition(TimeSpan.Zero);
        source.SampleRequested += this.OnSampleRequested;

        return source;
    }


    async Task RunTranscode()
    {
        try
        {
            var profile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.HD1080p);
            profile.Video.Width = (uint)this.dimensions.Width;
            profile.Video.Height = (uint)this.dimensions.Height;
            profile.Video.Bitrate = (uint)this.dimensions.Bitrate;
            profile.Video.FrameRate.Numerator = (uint)this.dimensions.FrameRate;
            profile.Video.FrameRate.Denominator = 1;

            // the capture has no audio track at all, so leaving the profile's audio stream in place
            // would make the transcoder wait forever for samples that never come
            profile.Audio = null;

            var transcoder = new MediaTranscoder { HardwareAccelerationEnabled = true };
            var prepared = await transcoder
                .PrepareMediaStreamSourceTranscodeAsync(this.source, this.output!.AsRandomAccessStream(), profile)
                .AsTask()
                .ConfigureAwait(false);

            if (!prepared.CanTranscode)
                throw new ScreenRecorderException($"Windows cannot encode this capture - {prepared.FailureReason}");

            await prepared.TranscodeAsync().AsTask().ConfigureAwait(false);
        }
        catch (Exception ex) when (!this.IsFinished)
        {
            this.OnPlatformStopped(ScreenRecordingFaultReason.EncoderFailed, ex);
        }
    }


    void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        var frame = sender.TryGetNextFrame();
        if (frame == null)
            return;

        MediaStreamSourceSampleRequest? request = null;
        MediaStreamSourceSampleRequestDeferral? deferral = null;
        IDirect3DSurface? surface = null;
        TimeSpan timestamp = TimeSpan.Zero;
        Direct3D11CaptureFrame? replaced;

        lock (this.gate)
        {
            if (this.ended)
            {
                frame.Dispose();
                return;
            }

            // the newest frame is what the screen shows now, whether or not it is encoded
            replaced = this.lastFrame;
            this.lastFrame = frame;

            var raw = frame.SystemRelativeTime.Ticks;
            if (this.startTicks < 0)
                this.startTicks = raw;

            // paused frames are dropped here, and the span is taken out of every later timestamp
            // once the first frame after resume arrives - see PauseTimeline. A frame that arrives
            // with nothing waiting for it is dropped rather than queued - the encoder is behind and
            // buffering would only make it further behind
            if (this.timeline.TryMap(raw, out var mapped) && this.pendingRequest != null)
            {
                this.timeline.Commit(raw, mapped);
                timestamp = TimeSpan.FromTicks(Math.Max(0, mapped - this.startTicks));
                this.lastTimestamp = timestamp;

                request = this.pendingRequest;
                deferral = this.pendingDeferral;
                this.pendingRequest = null;
                this.pendingDeferral = null;
                surface = frame.Surface;
            }
        }

        // the sample takes its own reference on the surface, so disposing the frame it came from
        // is safe and is what returns the buffer to the pool
        replaced?.Dispose();

        if (request != null)
            this.Deliver(request, deferral, surface, timestamp);
    }


    void Deliver(
        MediaStreamSourceSampleRequest request,
        MediaStreamSourceSampleRequestDeferral? deferral,
        IDirect3DSurface? surface,
        TimeSpan timestamp
    )
    {
        try
        {
            // a null sample is how a MediaStreamSource signals end of stream
            request.Sample = surface == null
                ? null
                : MediaStreamSample.CreateFromDirect3D11Surface(surface, timestamp);
        }
        catch (Exception ex)
        {
            this.Logger.SampleCreationFailed(ex);
            request.Sample = null;
        }
        finally
        {
            deferral?.Complete();
        }
    }


    // called under the gate once the stream has ended: the held frame, stamped at the stop time, the
    // first time the transcoder asks; null (end of stream) after that or when there is nothing to repeat
    IDirect3DSurface? TakeTail(out TimeSpan timestamp)
    {
        timestamp = this.Elapsed;
        if (this.tailWritten || this.lastFrame == null || this.startTicks < 0 || timestamp <= this.lastTimestamp)
            return null;

        this.tailWritten = true;
        this.lastTimestamp = timestamp;
        return this.lastFrame.Surface;
    }


    void OnSampleRequested(MediaStreamSource sender, MediaStreamSourceSampleRequestedEventArgs args)
    {
        IDirect3DSurface? tail;
        TimeSpan timestamp;

        lock (this.gate)
        {
            if (!this.ended)
            {
                this.pendingRequest = args.Request;
                this.pendingDeferral = args.Request.GetDeferral();
                return;
            }

            tail = this.TakeTail(out timestamp);
        }

        // after the repeated last frame, a null sample is what lets the transcoder finalise the file
        this.Deliver(args.Request, null, tail, timestamp);
    }


    void OnItemClosed(GraphicsCaptureItem sender, object args)
        => this.OnPlatformStopped(ScreenRecordingFaultReason.TargetLost, null);


    protected override Task OnPause(CancellationToken ct)
    {
        lock (this.gate)
            this.timeline.Pause();

        return Task.CompletedTask;
    }


    protected override Task OnResume(CancellationToken ct)
    {
        lock (this.gate)
            this.timeline.Resume();

        return Task.CompletedTask;
    }


    protected override async Task<ScreenRecordingResult> OnStop(CancellationToken ct)
    {
        this.EndStream();

        // the transcoder finalises the MP4 index once it sees the end-of-stream sample; killing it
        // early leaves a file with no moov atom, which no player will open
        if (this.transcode != null)
        {
            try
            {
                await this.transcode.WaitAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                this.Logger.TranscodeDidNotFinish();
            }
            catch (OperationCanceledException)
            {
                // the session is already marked finished, so nothing else will ever release the
                // frame pool, the D3D device or the output stream (which keeps the file locked)
                this.Teardown();
                throw;
            }
        }

        this.Teardown();

        var info = new FileInfo(this.outputPath);
        if (!info.Exists || info.Length == 0)
            throw new ScreenRecorderException("The transcoder produced no usable file");

        return new ScreenRecordingResult
        {
            FilePath = this.outputPath,
            Duration = this.lastTimestamp == TimeSpan.Zero ? this.Elapsed : this.lastTimestamp,
            ByteSize = info.Length,
            Width = this.dimensions.Width,
            Height = this.dimensions.Height,
            MimeType = "video/mp4"
        };
    }


    protected override Task OnCancel(CancellationToken ct)
    {
        this.EndStream();
        this.Teardown();

        return Task.CompletedTask;
    }


    void EndStream()
    {
        MediaStreamSourceSampleRequest? request;
        MediaStreamSourceSampleRequestDeferral? deferral;

        IDirect3DSurface? tail = null;
        TimeSpan timestamp = TimeSpan.Zero;

        lock (this.gate)
        {
            this.ended = true;
            request = this.pendingRequest;
            deferral = this.pendingDeferral;
            this.pendingRequest = null;
            this.pendingDeferral = null;

            if (request != null)
                tail = this.TakeTail(out timestamp);
        }

        // a request parked when the stop arrived must be released, or the transcoder waits forever -
        // with the last frame repeated at the stop time, then end of stream on the next request
        if (request != null)
            this.Deliver(request, deferral, tail, timestamp);

        try
        {
            this.session?.Dispose();
            this.session = null;
        }
        catch (Exception ex)
        {
            this.Logger.CaptureSessionDisposeFailed(ex);
        }
    }


    void Teardown()
    {
        lock (this.gate)
        {
            this.lastFrame?.Dispose();
            this.lastFrame = null;
        }

        if (this.framePool != null)
        {
            this.framePool.FrameArrived -= this.OnFrameArrived;
            this.framePool.Dispose();
            this.framePool = null;
        }

        this.item.Closed -= this.OnItemClosed;

        if (this.source != null)
        {
            this.source.SampleRequested -= this.OnSampleRequested;
            this.source = null;
        }

        this.output?.Dispose();
        this.output = null;

        this.device?.Dispose();
        this.device = null;
    }
}
