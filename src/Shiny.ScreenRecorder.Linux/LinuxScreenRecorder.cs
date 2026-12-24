using Microsoft.Extensions.Logging;
using Shiny.ScreenRecorder.Encoders;
using Shiny.ScreenRecorder.Infrastructure;
using Shiny.ScreenRecorder.Portal;

namespace Shiny.ScreenRecorder;


/// <summary>
/// The Linux implementation - the xdg-desktop-portal ScreenCast API for consent and frames,
/// GStreamer or FFmpeg for encoding.
/// </summary>
/// <remarks>
/// <para>Unlike every other platform in this module, the encoder is a child process rather than a
/// library. There is no managed way to consume a PipeWire stream, and the alternative - binding
/// libgstreamer or libpipewire - is a large permanent interop surface for something
/// <c>gst-launch-1.0</c> already does correctly.</para>
/// <para><b>The compositor owns target selection.</b> The portal shows its own picker during
/// <see cref="IScreenRecorder.Start"/> and the user chooses there, so
/// <see cref="GetTargets"/> throws and <see cref="ScreenRecordingRequest.Target"/> must be
/// null.</para>
/// <para>Requirements: a desktop session with a running <c>xdg-desktop-portal</c> that implements
/// ScreenCast (GNOME, KDE and wlroots all do), plus <c>gst-launch-1.0</c> with the good/bad plugin
/// sets, or <c>ffmpeg</c> on X11. <see cref="Capabilities"/> is probed from what is actually
/// installed, so a machine missing the pieces reports
/// <see cref="ScreenRecorderCapabilities.None"/> rather than failing at record time.</para>
/// </remarks>
public class LinuxScreenRecorder : AbstractScreenRecorder, IAsyncDisposable
{
    readonly ILogger<LinuxScreenRecorder> logger;
    readonly Lazy<EncoderKind> encoder;
    readonly Lazy<bool> hasPulseAudio;
    readonly Lazy<bool> ffmpegFallback;


    public LinuxScreenRecorder(ILogger<LinuxScreenRecorder> logger) : base(logger)
    {
        this.logger = logger;

        // probing spawns processes, so it happens once and lazily rather than in the constructor -
        // a DI container building the graph should not be shelling out
        this.encoder = new Lazy<EncoderKind>(DetectEncoder);
        this.hasPulseAudio = new Lazy<bool>(EncoderProbe.HasPulseAudio);

        // GStreamer is preferred whenever it is installed, but it is only usable through a portal;
        // an X11 session with ffmpeg as well still records when no portal is running
        this.ffmpegFallback = new Lazy<bool>(() => EncoderProbe.IsX11 && EncoderProbe.Exists("ffmpeg"));
    }


    static EncoderKind DetectEncoder()
    {
        if (EncoderProbe.Exists("gst-launch-1.0"))
            return EncoderKind.GStreamer;

        // x11grab only exists on X11; on Wayland an installed ffmpeg is no help at all
        if (EncoderProbe.IsX11 && EncoderProbe.Exists("ffmpeg"))
            return EncoderKind.FfmpegX11;

        return EncoderKind.None;
    }


    public override ScreenRecorderCapabilities Capabilities
    {
        get
        {
            if (this.encoder.Value == EncoderKind.None)
                return ScreenRecorderCapabilities.None;

            var caps = ScreenRecorderCapabilities.Recording
                | ScreenRecorderCapabilities.CursorToggle
                | ScreenRecorderCapabilities.FrameRateControl
                | ScreenRecorderCapabilities.BitrateControl
                | ScreenRecorderCapabilities.Downscaling;

            if (this.hasPulseAudio.Value)
            {
                caps |= ScreenRecorderCapabilities.Microphone;

                // system audio is a monitor source, which only GStreamer's pulsesrc can be pointed
                // at by name; the ffmpeg fallback records the default input instead
                if (this.encoder.Value == EncoderKind.GStreamer)
                    caps |= ScreenRecorderCapabilities.SystemAudio;
            }

            return caps;
        }
    }


    protected override string PlatformReason => this.encoder.Value == EncoderKind.None
        ? "no usable encoder was found - install gstreamer1.0-tools with the good and bad plugin sets, or ffmpeg on an X11 session"
        : "the desktop portal runs its own picker and does not disclose a list of displays or windows, and neither gst-launch nor ffmpeg can pause a running pipeline";


    public override async Task<AccessState> RequestAccess(ScreenRecordingRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (this.encoder.Value == EncoderKind.None)
            return AccessState.NotSupported;

        if (this.encoder.Value == EncoderKind.FfmpegX11)
            return AccessState.Available;

        await using var portal = new ScreenCastPortal(this.logger);
        var available = await portal.IsAvailable(ct).ConfigureAwait(false);

        // the portal shows its consent picker per recording and cannot be pre-approved, so this
        // only answers whether a portal is there to ask
        if (available)
            return AccessState.Unknown;

        return this.CanFallBackToFfmpeg(request) ? AccessState.Available : AccessState.NotSupported;
    }


    protected override async Task<AbstractScreenRecording> OnStart(
        ScreenRecordingRequest request,
        string? outputPath,
        CancellationToken ct
    )
    {
        if (this.encoder.Value == EncoderKind.None)
            throw ScreenRecorderNotSupportedException.For(ScreenRecorderCapabilities.Recording, this.PlatformReason);

        if (request.Target != null)
            throw ScreenRecorderNotSupportedException.For(ScreenRecorderCapabilities.DisplaySelection, this.PlatformReason);

        return this.encoder.Value == EncoderKind.GStreamer
            ? await this.StartGStreamer(request, outputPath!, ct).ConfigureAwait(false)
            : this.StartFfmpeg(request, outputPath!);
    }


    async Task<AbstractScreenRecording> StartGStreamer(ScreenRecordingRequest request, string outputPath, CancellationToken ct)
    {
        var portal = new ScreenCastPortal(this.logger);
        try
        {
            var portalAvailable = await portal.IsAvailable(ct).ConfigureAwait(false);
            if (!portalAvailable && this.CanFallBackToFfmpeg(request))
            {
                await portal.DisposeAsync().ConfigureAwait(false);
                return this.StartFfmpeg(request, outputPath);
            }

            var stream = await portal.Start(request.ShowCursor, ct).ConfigureAwait(false);

            // the portal's size hint is the real capture size where it is given. Without it the
            // pipeline doesn't fix a size at all - PipeWire negotiates the source's own, so the
            // aspect ratio is kept - and the size here only feeds the bitrate estimate; the
            // result reads the real one back from the file
            var sizeKnown = stream.Width is > 0 && stream.Height is > 0;
            var dimensions = sizeKnown
                ? VideoDimensions.From(request, stream.Width!.Value, stream.Height!.Value)
                : VideoDimensions.From(request, 1920, 1080);

            var monitor = request.IncludeSystemAudio ? EncoderProbe.GetDefaultMonitorSource() : null;
            if (request.IncludeSystemAudio && monitor == null)
                throw new ScreenRecorderException("System audio was requested but no PulseAudio default sink could be found to monitor");

            var command = EncoderCommandBuilder.GStreamer(
                stream.NodeId,
                dimensions,
                outputPath,
                monitor,
                request.IncludeMicrophone,
                fixedSize: sizeKnown,
                maxWidth: request.MaxWidth
            );

            this.logger.EncoderCommandBuilt(command.Display);

            var recording = new LinuxScreenRecording(
                request,
                this.Capabilities,
                this.PlatformReason,
                command,
                dimensions,
                outputPath,
                portal,
                this.logger,
                sizeKnown
            );

            recording.Start();

            return recording;
        }
        catch
        {
            await portal.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }


    // the ffmpeg path records the default input rather than a monitor source, so it cannot stand
    // in for a request that asked for system audio
    bool CanFallBackToFfmpeg(ScreenRecordingRequest request)
        => !request.IncludeSystemAudio && this.ffmpegFallback.Value;


    AbstractScreenRecording StartFfmpeg(ScreenRecordingRequest request, string outputPath)
    {
        // x11grab captures the whole display, so the request's MaxWidth is applied as a scale
        // filter off the grabbed size and the native size is whatever X reports through the grab
        // itself; this size only feeds the bitrate estimate, the result reads the real one back
        var dimensions = VideoDimensions.From(request, 1920, 1080);

        var command = EncoderCommandBuilder.FfmpegX11(
            EncoderProbe.Display,
            dimensions,
            outputPath,
            request.ShowCursor,
            request.IncludeMicrophone,
            request.MaxWidth
        );

        this.logger.EncoderCommandBuilt(command.Display);

        var recording = new LinuxScreenRecording(
            request,
            this.Capabilities,
            this.PlatformReason,
            command,
            dimensions,
            outputPath,
            null,
            this.logger,
            false
        );

        recording.Start();

        return recording;
    }


    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
