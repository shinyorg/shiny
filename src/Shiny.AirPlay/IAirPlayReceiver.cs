using System.Net;

namespace Shiny.AirPlay;


/// <summary>
/// Makes this device an AirPlay audio receiver (an AirPlay 1 / RAOP speaker) that iPhones, iPads, Macs,
/// Apple TVs and other senders can stream to.
/// </summary>
/// <remarks>
/// <para>Android, macOS, Mac Catalyst, Windows and Linux. iOS cannot receive - see
/// <see cref="AirPlayReceiverCapabilities.AudioReceiving"/>. Video is not received on any platform.</para>
/// <para>The receiver appears as an AirPlay 1 speaker, so senders cannot group it into AirPlay 2
/// multi-room playback.</para>
/// </remarks>
public interface IAirPlayReceiver
{
    /// <summary>What this platform can do. Check before offering a feature.</summary>
    AirPlayReceiverCapabilities Capabilities { get; }

    /// <summary>Where the receiver is in its lifecycle.</summary>
    AirPlayReceiverState State { get; }

    /// <summary>Fires whenever <see cref="State"/> moves. Raised on a background thread.</summary>
    event EventHandler<AirPlayReceiverState>? StateChanged;

    /// <summary>
    /// Asks for whatever the platform gates receiving behind (Android 13+: notification permission for the
    /// foreground service notification).
    /// </summary>
    Task<AccessState> RequestAccess(CancellationToken ct = default);

    /// <summary>
    /// Starts the receiver and advertises it on the local network. One receiver per app.
    /// </summary>
    /// <exception cref="AirPlayNotSupportedException"><see cref="AirPlayReceiverCapabilities.AudioReceiving"/> is not set.</exception>
    /// <exception cref="AirPlayException">A receiver is already running, or the port could not be opened.</exception>
    Task<IAirPlayReceiverHost> Start(AirPlayReceiverOptions options, CancellationToken ct = default);
}


/// <summary>
/// A running receiver. Dispose it to stop advertising and drop any connected sender.
/// </summary>
public interface IAirPlayReceiverHost : IAsyncDisposable
{
    /// <summary>The name senders see - the requested one, or a renamed one if it was already taken on the network.</summary>
    string Name { get; }

    /// <summary>The TCP port the receiver listens on.</summary>
    int Port { get; }

    /// <summary>The sender currently streaming, if any.</summary>
    IAirPlayIncomingSession? CurrentSession { get; }

    /// <summary>A sender connected. Raised on a background thread.</summary>
    event EventHandler<IAirPlayIncomingSession>? SessionStarted;

    /// <summary>A sender disconnected or was replaced. Raised on a background thread.</summary>
    event EventHandler<IAirPlayIncomingSession>? SessionEnded;
}


/// <summary>
/// One sender streaming to the receiver.
/// </summary>
public interface IAirPlayIncomingSession
{
    /// <summary>The sender's name, when it sent one (iOS sends the device name).</summary>
    string? SenderName { get; }

    /// <summary>Where the sender is connecting from.</summary>
    IPAddress SenderAddress { get; }

    /// <summary>The PCM layout of <see cref="ReadAudio"/>: signed 16-bit little-endian, interleaved.</summary>
    AirPlayAudioFormat Format { get; }

    /// <summary>The volume the sender asked for, 0 (mute) to 1.</summary>
    double Volume { get; }

    /// <summary>The now-playing information, once the sender has sent some.</summary>
    AirPlayMetadata? Metadata { get; }

    /// <summary>The playback position, once the sender has sent one.</summary>
    AirPlayProgress? Progress { get; }

    /// <summary>The sender changed the volume.</summary>
    event EventHandler<double>? VolumeChanged;

    /// <summary>The sender sent new now-playing information or artwork.</summary>
    event EventHandler<AirPlayMetadata>? MetadataChanged;

    /// <summary>The sender sent a new position.</summary>
    event EventHandler<AirPlayProgress>? ProgressChanged;

    /// <summary>
    /// The decoded audio, yielded at the moment it should be heard - ordered, de-jittered, with gaps
    /// filled with silence. The sender's volume is not applied.
    /// </summary>
    /// <remarks>
    /// Only with <see cref="AirPlayPlaybackMode.Manual"/>. In <see cref="AirPlayPlaybackMode.Automatic"/>
    /// the receiver plays the audio itself and this throws.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The receiver is in automatic playback mode.</exception>
    IAsyncEnumerable<AirPlayAudioFrame> ReadAudio(CancellationToken ct = default);

    /// <summary>True when the sender advertised a remote control endpoint, so <see cref="SendCommand"/> can reach it.</summary>
    bool CanSendCommands { get; }

    /// <summary>Asks the sender to play, pause, skip or change volume (DACP).</summary>
    /// <exception cref="AirPlayNotSupportedException"><see cref="CanSendCommands"/> is false.</exception>
    Task SendCommand(AirPlayRemoteCommand command, CancellationToken ct = default);

    /// <summary>Drops the sender.</summary>
    Task Disconnect(CancellationToken ct = default);
}
