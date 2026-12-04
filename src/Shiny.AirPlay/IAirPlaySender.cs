namespace Shiny.AirPlay;


/// <summary>
/// Finds AirPlay devices on the local network and streams audio to them.
/// </summary>
/// <remarks>
/// <para>Audio goes out over AirPlay 1 (RAOP) to receivers that accept it unpaired - most third-party
/// speakers and AV receivers, AirPort Express, shairport-sync - and over AirPlay 2 realtime audio,
/// with HomeKit pairing, to Apple TV, HomePod and the macOS AirPlay Receiver. Which one a device
/// gets is decided per device; <see cref="IAirPlayAudioSession.Protocol"/> says which was used.</para>
/// <para>Screen mirroring and video are not part of this library on any platform - see
/// <see cref="AirPlaySenderCapabilities.ScreenMirroring"/>.</para>
/// <para>Read <see cref="Capabilities"/> before offering a feature; anything unavailable throws
/// <see cref="AirPlayNotSupportedException"/>.</para>
/// </remarks>
public interface IAirPlaySender
{
    /// <summary>What this platform can do. Check before offering a feature.</summary>
    AirPlaySenderCapabilities Capabilities { get; }

    /// <summary>
    /// Asks for whatever the platform gates sending behind.
    /// </summary>
    /// <remarks>
    /// <para>iOS and Mac Catalyst: triggers the local network prompt (there is no API to read its answer,
    /// so a granted prompt still reports <see cref="AccessState.Unknown"/> until a device is found).</para>
    /// <para>With <paramref name="systemAudio"/>: Android asks for <c>RECORD_AUDIO</c> (the MediaProjection
    /// consent itself can only be shown by <see cref="IAirPlayAudioSession.StartSystemAudio"/>), macOS asks
    /// for the Screen Recording grant, which is what ScreenCaptureKit's audio capture sits behind.</para>
    /// </remarks>
    /// <param name="systemAudio">Also ask for what <see cref="IAirPlayAudioSession.StartSystemAudio"/> needs.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<AccessState> RequestAccess(bool systemAudio = false, CancellationToken ct = default);

    /// <summary>
    /// Continuously browses for AirPlay devices. Runs until the token is cancelled.
    /// </summary>
    /// <remarks>
    /// <c>_raop._tcp</c> and <c>_airplay._tcp</c> advertisements are merged into one
    /// <see cref="AirPlayDevice"/> per device id. A device is reported again as
    /// <see cref="AirPlayDeviceChangeType.Updated"/> when the second advertisement arrives.
    /// </remarks>
    IAsyncEnumerable<AirPlayDeviceChange> Discover(CancellationToken ct = default);

    /// <summary>
    /// Opens an audio session to a device. You can hold several at once - one per speaker.
    /// </summary>
    /// <exception cref="AirPlayPairingRequiredException">The device needs <see cref="Pair"/> with a PIN first.</exception>
    /// <exception cref="AirPlayAuthenticationException">The password was missing or wrong, or pairing was refused.</exception>
    /// <exception cref="AirPlayException">The device could not be reached or refused the session.</exception>
    Task<IAirPlayAudioSession> Connect(AirPlayDevice device, AirPlayConnectOptions? options = null, CancellationToken ct = default);

    /// <summary>The sessions that are currently open.</summary>
    IReadOnlyList<IAirPlayAudioSession> Sessions { get; }

    /// <summary>
    /// Pairs with a device that shows a PIN on screen (an Apple TV set to require one). The credentials
    /// are kept in the <see cref="IAirPlayCredentialStore"/> and used by every later <see cref="Connect"/>.
    /// </summary>
    /// <remarks>
    /// Devices that pair transiently (HomePod, most Apple TVs, the macOS receiver) never need this -
    /// <see cref="Connect"/> pairs on its own. Call it after <see cref="Connect"/> threw
    /// <see cref="AirPlayPairingRequiredException"/>, or when
    /// <see cref="AirPlayDevice.Pairing"/> is <see cref="AirPlayPairingRequirement.Pin"/>.
    /// </remarks>
    /// <param name="device">The device to pair with.</param>
    /// <param name="pinProvider">Called once the device is showing its PIN. Return the PIN the user typed, or null to cancel.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="AirPlayAuthenticationException">The PIN was wrong.</exception>
    Task Pair(AirPlayDevice device, Func<CancellationToken, Task<string?>> pinProvider, CancellationToken ct = default);

    /// <summary>Forgets the stored pairing for a device.</summary>
    Task Unpair(AirPlayDevice device, CancellationToken ct = default);

    /// <summary>True when credentials from <see cref="Pair"/> are stored for the device.</summary>
    Task<bool> IsPaired(AirPlayDevice device, CancellationToken ct = default);

    /// <summary>
    /// Shows the operating system's AirPlay picker (<c>AVRoutePickerView</c>), which routes the app's own
    /// audio and <c>AVPlayer</c> output. The app is never told which device the user chose.
    /// </summary>
    /// <exception cref="AirPlayNotSupportedException">Not iOS, Mac Catalyst or macOS.</exception>
    Task ShowSystemRoutePicker(CancellationToken ct = default);

    /// <summary>
    /// True when the operating system is currently sending the app's (iOS, Mac Catalyst) or the
    /// machine's (macOS) audio to an AirPlay device. Always false where
    /// <see cref="AirPlaySenderCapabilities.SystemRoutePicker"/> is not set.
    /// </summary>
    bool IsSystemRouteAirPlay { get; }
}
