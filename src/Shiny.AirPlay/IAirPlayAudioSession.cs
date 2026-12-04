namespace Shiny.AirPlay;


/// <summary>
/// A live audio stream to one AirPlay device. Dispose it to tear the session down.
/// </summary>
public interface IAirPlayAudioSession : IAsyncDisposable
{
    /// <summary>The device being streamed to.</summary>
    AirPlayDevice Device { get; }

    /// <summary>Which AirPlay protocol the session negotiated.</summary>
    AirPlayProtocol Protocol { get; }

    /// <summary>Where the session is in its lifecycle.</summary>
    AirPlaySessionState State { get; }

    /// <summary>
    /// Fires whenever <see cref="State"/> moves, including when the device drops the session.
    /// Raised on a background thread.
    /// </summary>
    event EventHandler<AirPlaySessionState>? StateChanged;

    /// <summary>The PCM layout <see cref="Write"/> expects: signed 16-bit little-endian, 44.1 kHz, stereo, interleaved.</summary>
    AirPlayAudioFormat Format { get; }

    /// <summary>How far behind real time the device plays what you write (about two seconds).</summary>
    TimeSpan Latency { get; }

    /// <summary>
    /// Queues PCM for the device. Waits while the send buffer is full, so a loop that calls it
    /// streams in real time. Partial frames are carried over to the next call.
    /// </summary>
    /// <exception cref="InvalidOperationException">System audio is being streamed - <see cref="StopSystemAudio"/> first.</exception>
    ValueTask Write(ReadOnlyMemory<byte> pcm, CancellationToken ct = default);

    /// <summary>The volume last sent, 0 (mute) to 1.</summary>
    double Volume { get; }

    /// <summary>Sets the device volume, 0 (mute) to 1.</summary>
    Task SetVolume(double volume, CancellationToken ct = default);

    /// <summary>Sends the now-playing title, artist, album and artwork.</summary>
    Task SetMetadata(AirPlayMetadata metadata, CancellationToken ct = default);

    /// <summary>Sends the playback position the device shows.</summary>
    Task SetProgress(TimeSpan position, TimeSpan duration, CancellationToken ct = default);

    /// <summary>Stops sending audio and drops what the device has buffered. <see cref="Resume"/> picks up again.</summary>
    Task Pause(CancellationToken ct = default);

    /// <summary>Resumes after <see cref="Pause"/>.</summary>
    Task Resume(CancellationToken ct = default);

    /// <summary>Drops everything queued here and on the device - call it when the user seeks or skips.</summary>
    Task Flush(CancellationToken ct = default);

    /// <summary>
    /// The device's own controls - remote, buttons, Siri - asking the app to play, pause, skip or change volume.
    /// Needs <see cref="AirPlaySenderCapabilities.RemoteCommands"/>. Raised on a background thread.
    /// </summary>
    event EventHandler<AirPlayRemoteCommand>? RemoteCommand;

    /// <summary>
    /// Streams everything the device is playing instead of what you <see cref="Write"/>.
    /// </summary>
    /// <remarks>
    /// <para>Android 10+ captures other apps' audio through MediaProjection (a consent dialog is shown every
    /// time, and apps that opt out of capture are silent). macOS 13+ uses ScreenCaptureKit, which needs the
    /// Screen Recording grant. Windows uses WASAPI loopback on the default output device. Linux records the
    /// PulseAudio / PipeWire monitor of the default sink.</para>
    /// <para>Mute the local output yourself if you don't want to hear it twice - capture works on what the
    /// device would play.</para>
    /// </remarks>
    /// <exception cref="AirPlayNotSupportedException"><see cref="AirPlaySenderCapabilities.SystemAudioCapture"/> is not set.</exception>
    /// <exception cref="AirPlayPermissionException">The user declined, or a permission or manifest entry is missing.</exception>
    Task StartSystemAudio(CancellationToken ct = default);

    /// <summary>Stops system audio capture. The session stays open for <see cref="Write"/>.</summary>
    Task StopSystemAudio(CancellationToken ct = default);

    /// <summary>True while <see cref="StartSystemAudio"/> is feeding the session.</summary>
    bool IsStreamingSystemAudio { get; }
}
