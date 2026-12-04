namespace Shiny.AirPlay.Protocol;


/// <summary>
/// One negotiated audio stream to a device - RAOP or AirPlay 2. The session above it does pacing and buffering.
/// </summary>
internal interface IAirPlayTransport : IAsyncDisposable
{
    AirPlayProtocol Protocol { get; }
    TimeSpan Latency { get; }

    /// <summary>The device's DACP remote-control id for this stream (sent as Active-Remote).</summary>
    string ActiveRemote { get; }

    /// <summary>Sends one packet's worth (352 frames) of s16le stereo PCM. Called from the pump thread only.</summary>
    void SendAudio(ReadOnlySpan<byte> pcm);

    Task SetVolume(double volume, CancellationToken ct);
    Task SetMetadata(AirPlayMetadata metadata, CancellationToken ct);
    Task SetProgress(TimeSpan position, TimeSpan duration, CancellationToken ct);
    Task Flush(CancellationToken ct);

    /// <summary>The device dropped the stream (keep-alive failed, connection closed). Null exception = clean close.</summary>
    event EventHandler<Exception?>? Closed;
}


/// <summary>Values both transports need from the sender.</summary>
internal sealed record AirPlayTransportContext(
    string DacpId,
    string ActiveRemote,
    string SenderName,
    string SenderDeviceId,
    AirPlayControllerIdentity? Identity,
    AirPlayPairingCredentials? Credentials
);
