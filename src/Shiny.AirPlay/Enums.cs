namespace Shiny.AirPlay;


/// <summary>
/// The sending features the current platform can perform.
/// </summary>
[Flags]
public enum AirPlaySenderCapabilities
{
    /// <summary>Nothing.</summary>
    None = 0,

    /// <summary>Discover devices and stream PCM to them. Every platform.</summary>
    AudioStreaming = 1,

    /// <summary>
    /// <see cref="IAirPlaySender.ShowSystemRoutePicker"/> and <see cref="IAirPlaySender.IsSystemRouteAirPlay"/> work.
    /// iOS, Mac Catalyst and macOS.
    /// </summary>
    SystemRoutePicker = 2,

    /// <summary>
    /// <see cref="IAirPlayAudioSession.StartSystemAudio"/> works. Android 10+, macOS 13+, Windows and Linux
    /// (with PulseAudio or PipeWire). Never iOS or Mac Catalyst - apps cannot capture other apps' audio there.
    /// </summary>
    SystemAudioCapture = 4,

    /// <summary>The device's remote and buttons reach <see cref="IAirPlayAudioSession.RemoteCommand"/>.</summary>
    RemoteCommands = 8,

    /// <summary>HomeKit pairing (transient and PIN), needed for Apple TV, HomePod and the macOS receiver.</summary>
    Pairing = 16,

    /// <summary>
    /// Screen mirroring. Never set: mirroring needs Apple's FairPlay keys, which are only licensed to
    /// hardware makers. On iOS and macOS the user starts mirroring from Control Center.
    /// </summary>
    ScreenMirroring = 32
}


/// <summary>
/// The receiving features the current platform can perform.
/// </summary>
[Flags]
public enum AirPlayReceiverCapabilities
{
    /// <summary>Nothing.</summary>
    None = 0,

    /// <summary>Act as an AirPlay 1 audio receiver. Android, macOS, Mac Catalyst, Windows and Linux; never iOS.</summary>
    AudioReceiving = 1,

    /// <summary><see cref="AirPlayPlaybackMode.Automatic"/> plays through the device's speakers.</summary>
    AutomaticPlayback = 2,

    /// <summary>The receiver keeps running with the app in the background (Android: a foreground service).</summary>
    BackgroundReceiving = 4,

    /// <summary><see cref="IAirPlayIncomingSession.SendCommand"/> can control the sender.</summary>
    RemoteCommands = 8,

    /// <summary>
    /// Receiving video or mirroring. Never set: it needs Apple's FairPlay keys. On macOS 12+ the operating
    /// system's own AirPlay Receiver does it, without an API.
    /// </summary>
    VideoReceiving = 16
}


/// <summary>The AirPlay protocol a session runs over.</summary>
public enum AirPlayProtocol
{
    /// <summary>AirPlay 1 audio (RAOP) - no pairing, RSA/AES encrypted.</summary>
    Raop,

    /// <summary>AirPlay 2 realtime audio over a HomeKit-paired, ChaCha20-Poly1305 encrypted session.</summary>
    AirPlay2
}


/// <summary>What pairing a device needs before it accepts audio.</summary>
public enum AirPlayPairingRequirement
{
    /// <summary>None - the device accepts an unpaired session.</summary>
    None,

    /// <summary>Transient pairing, which <see cref="IAirPlaySender.Connect"/> does on its own.</summary>
    Transient,

    /// <summary>A PIN shown on the device - call <see cref="IAirPlaySender.Pair"/> once first.</summary>
    Pin
}


/// <summary>Where an audio session is in its lifecycle.</summary>
public enum AirPlaySessionState
{
    /// <summary>Connecting, pairing and setting up.</summary>
    Connecting,

    /// <summary>Audio is flowing.</summary>
    Streaming,

    /// <summary>Paused with <see cref="IAirPlayAudioSession.Pause"/>.</summary>
    Paused,

    /// <summary>Closed - disposed, or the device dropped the session. Final.</summary>
    Disconnected,

    /// <summary>Failed. Final.</summary>
    Faulted
}


/// <summary>Where the receiver is in its lifecycle.</summary>
public enum AirPlayReceiverState
{
    /// <summary>Not running.</summary>
    Stopped,

    /// <summary>Opening the port and advertising.</summary>
    Starting,

    /// <summary>Advertised and waiting for a sender.</summary>
    Advertising,

    /// <summary>A sender is streaming.</summary>
    Receiving,

    /// <summary>Failed and stopped.</summary>
    Faulted
}


/// <summary>How a discovered device changed.</summary>
public enum AirPlayDeviceChangeType
{
    /// <summary>First seen.</summary>
    Appeared,

    /// <summary>Its advertisement changed or a second one arrived.</summary>
    Updated,

    /// <summary>Gone from the network.</summary>
    Disappeared
}


/// <summary>A remote control command (DACP).</summary>
public enum AirPlayRemoteCommand
{
    /// <summary>Start playing.</summary>
    Play,
    /// <summary>Pause.</summary>
    Pause,
    /// <summary>Toggle play / pause.</summary>
    PlayPause,
    /// <summary>Stop.</summary>
    Stop,
    /// <summary>Next track.</summary>
    Next,
    /// <summary>Previous track.</summary>
    Previous,
    /// <summary>Volume up a step.</summary>
    VolumeUp,
    /// <summary>Volume down a step.</summary>
    VolumeDown,
    /// <summary>Toggle mute.</summary>
    ToggleMute,
    /// <summary>Shuffle on / off.</summary>
    ToggleShuffle,
    /// <summary>Cycle repeat.</summary>
    ToggleRepeat
}


/// <summary>What the receiver does with audio.</summary>
public enum AirPlayPlaybackMode
{
    /// <summary>Plays it through the device's audio output.</summary>
    Automatic,

    /// <summary>Hands it to <see cref="IAirPlayIncomingSession.ReadAudio"/> and plays nothing.</summary>
    Manual
}


/// <summary>What the receiver does when a second sender connects.</summary>
public enum AirPlaySessionPolicy
{
    /// <summary>The new sender takes over (what Apple devices do).</summary>
    Replace,

    /// <summary>The new sender is turned away while one is streaming.</summary>
    Reject
}


/// <summary>
/// The AirPlay feature bits a device advertises (<c>ft</c> / <c>features</c>). Only the bits this library
/// reads are named; the raw value is kept.
/// </summary>
[Flags]
public enum AirPlayFeatures : ulong
{
    /// <summary>None.</summary>
    None = 0,
    /// <summary>AirPlay video (v1).</summary>
    Video = 1UL << 0,
    /// <summary>Photos.</summary>
    Photo = 1UL << 1,
    /// <summary>Screen mirroring.</summary>
    Screen = 1UL << 7,
    /// <summary>Audio.</summary>
    Audio = 1UL << 9,
    /// <summary>Redundant audio packets.</summary>
    AudioRedundant = 1UL << 11,
    /// <summary>FairPlay authentication.</summary>
    FairPlayAuthentication = 1UL << 14,
    /// <summary>Accepts artwork.</summary>
    MetadataArtwork = 1UL << 15,
    /// <summary>Accepts track progress.</summary>
    MetadataProgress = 1UL << 16,
    /// <summary>Accepts now-playing text (DAAP).</summary>
    MetadataText = 1UL << 17,
    /// <summary>RSA authentication (AirPort Express).</summary>
    RsaAuthentication = 1UL << 23,
    /// <summary>MFi authentication.</summary>
    MfiAuthentication = 1UL << 26,
    /// <summary>Legacy (PIN) pairing.</summary>
    SupportsLegacyPairing = 1UL << 27,
    /// <summary>Unified advertiser info.</summary>
    HasUnifiedAdvertiserInfo = 1UL << 30,
    /// <summary>CarPlay.</summary>
    IsCarPlay = 1UL << 32,
    /// <summary>Unified media control - the AirPlay 2 marker this library goes by.</summary>
    SupportsUnifiedMediaControl = 1UL << 38,
    /// <summary>Buffered audio.</summary>
    SupportsBufferedAudio = 1UL << 40,
    /// <summary>PTP timing.</summary>
    SupportsPtp = 1UL << 41,
    /// <summary>System pairing.</summary>
    SupportsSystemPairing = 1UL << 43,
    /// <summary>HomeKit pairing and access control.</summary>
    SupportsHKPairingAndAccessControl = 1UL << 46,
    /// <summary>CoreUtils pairing and encryption.</summary>
    SupportsCoreUtilsPairingAndEncryption = 1UL << 48,
    /// <summary>Unified pair-setup and MFi.</summary>
    SupportsUnifiedPairSetupAndMfi = 1UL << 51
}
