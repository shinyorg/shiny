namespace Shiny.AirPlay.Infrastructure;


/// <summary>
/// Everything platform-specific the managed AirPlay core needs. One implementation per platform:
/// AndroidAirPlayPlatform, AppleAirPlayPlatform (iOS + Mac Catalyst), MacOSAirPlayPlatform,
/// WindowsAirPlayPlatform and NetAirPlayPlatform (Linux / plain .NET).
/// </summary>
internal interface IAirPlayPlatform
{
    AirPlaySenderCapabilities SenderCapabilities { get; }
    AirPlayReceiverCapabilities ReceiverCapabilities { get; }

    /// <summary>The name to send as the sender / default receiver name (device name, machine name).</summary>
    string DeviceName { get; }

    Task<AccessState> RequestSenderAccess(bool systemAudio, CancellationToken ct);
    Task<AccessState> RequestReceiverAccess(CancellationToken ct);

    /// <summary>A new speaker output, or null when <see cref="AirPlayReceiverCapabilities.AutomaticPlayback"/> is not set.</summary>
    IAudioOutput? CreateAudioOutput();

    /// <summary>A new system audio capture, or null when <see cref="AirPlaySenderCapabilities.SystemAudioCapture"/> is not set.</summary>
    ISystemAudioCapture? CreateSystemAudioCapture();

    /// <summary>Throws <see cref="AirPlayNotSupportedException"/> where <see cref="AirPlaySenderCapabilities.SystemRoutePicker"/> is not set.</summary>
    Task ShowSystemRoutePicker(CancellationToken ct);

    bool IsSystemRouteAirPlay { get; }

    /// <summary>
    /// Keeps the process alive and the network awake while streaming or receiving (Android: a foreground
    /// service + Wi-Fi lock). Dispose to release. Reference counted by the caller - each call gets its own handle.
    /// </summary>
    IDisposable BeginBackgroundWork(AirPlayBackgroundWork work);
}


internal enum AirPlayBackgroundWork
{
    Sending,
    SystemAudioCapture,
    Receiving
}


/// <summary>
/// A speaker output for the receiver. Always interleaved signed 16-bit little-endian PCM.
/// </summary>
/// <remarks>
/// The receiver calls <see cref="Write"/> from one dedicated playout thread, at the moment the audio should
/// be heard. Implementations may block in <see cref="Write"/> while their device buffer is full (AudioTrack,
/// pa_simple_write, WASAPI) - that is what paces the playout thread - but must not buffer more than about
/// 200 ms of their own.
/// </remarks>
internal interface IAudioOutput : IDisposable
{
    void Start(AirPlayAudioFormat format);
    void Write(ReadOnlySpan<byte> pcm);

    /// <summary>Linear gain, 0 (mute) to 1.</summary>
    void SetVolume(double volume);

    /// <summary>Drop anything queued in the device (the sender seeked).</summary>
    void Flush();

    void Stop();
}


/// <summary>
/// Captures what the device is playing and hands it over as interleaved signed 16-bit little-endian PCM
/// at 44.1 kHz stereo (convert and resample with <see cref="AudioConvert"/> / <see cref="StereoResampler"/>).
/// </summary>
internal interface ISystemAudioCapture : IAsyncDisposable
{
    /// <summary>
    /// Starts capturing. <paramref name="onPcm"/> is called on the capture thread; it copies what it needs and
    /// returns quickly. Shows any consent UI the platform needs and throws
    /// <see cref="AirPlayPermissionException"/> if the user declines.
    /// </summary>
    Task Start(Action<ReadOnlySpan<byte>> onPcm, CancellationToken ct);

    Task Stop();

    /// <summary>The OS ended the capture on its own (the user revoked it, the device went away).</summary>
    event EventHandler<Exception?>? Ended;
}
