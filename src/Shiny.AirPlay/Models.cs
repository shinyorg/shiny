using System.Net;

namespace Shiny.AirPlay;


/// <summary>
/// An AirPlay device found on the network.
/// </summary>
public sealed record AirPlayDevice
{
    /// <summary>The device id (usually its MAC address, eg "AA:BB:CC:DD:EE:FF"). Stable across restarts.</summary>
    public required string Id { get; init; }

    /// <summary>The name the user gave the device.</summary>
    public required string Name { get; init; }

    /// <summary>The model identifier, eg "AppleTV11,1", "AudioAccessory5,1", when advertised.</summary>
    public string? Model { get; init; }

    /// <summary>The host name, eg "Living-Room.local".</summary>
    public string? HostName { get; init; }

    /// <summary>The device's addresses.</summary>
    public IReadOnlyList<IPAddress> Addresses { get; init; } = Array.Empty<IPAddress>();

    /// <summary>The RTSP port of the <c>_raop._tcp</c> service, or 0 when the device did not advertise one.</summary>
    public int RaopPort { get; init; }

    /// <summary>The port of the <c>_airplay._tcp</c> service, or 0 when the device did not advertise one.</summary>
    public int AirPlayPort { get; init; }

    /// <summary>The feature bits the device advertised.</summary>
    public AirPlayFeatures Features { get; init; }

    /// <summary>The device asks for a password (<see cref="AirPlayConnectOptions.Password"/>).</summary>
    public bool RequiresPassword { get; init; }

    /// <summary>What pairing <see cref="IAirPlaySender.Connect"/> will need.</summary>
    public AirPlayPairingRequirement Pairing { get; init; }

    /// <summary>The device accepts an audio stream from this library.</summary>
    public bool SupportsAudio { get; init; }

    /// <summary>The raw TXT records of both advertisements, keyed by service type then key.</summary>
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> TxtRecords { get; init; } =
        new Dictionary<string, IReadOnlyDictionary<string, string>>();

    /// <inheritdoc />
    public override string ToString() => $"{this.Name} ({this.Id}, {this.Model ?? "unknown model"})";
}


/// <summary>A device appearing, changing or leaving the network.</summary>
public sealed record AirPlayDeviceChange(AirPlayDevice Device, AirPlayDeviceChangeType Type);


/// <summary>Now-playing information.</summary>
public sealed record AirPlayMetadata
{
    /// <summary>The track title.</summary>
    public string? Title { get; init; }

    /// <summary>The artist.</summary>
    public string? Artist { get; init; }

    /// <summary>The album.</summary>
    public string? Album { get; init; }

    /// <summary>JPEG or PNG artwork bytes.</summary>
    public ReadOnlyMemory<byte>? Artwork { get; init; }

    /// <summary>"image/jpeg" or "image/png". Required when <see cref="Artwork"/> is set.</summary>
    public string? ArtworkMimeType { get; init; }
}


/// <summary>A playback position.</summary>
public sealed record AirPlayProgress(TimeSpan Position, TimeSpan Duration);


/// <summary>
/// A block of decoded PCM from a sender.
/// </summary>
/// <param name="Pcm">Interleaved signed 16-bit little-endian samples in <see cref="IAirPlayIncomingSession.Format"/>.</param>
/// <param name="RtpTimestamp">The sender's sample clock for the first sample in the block.</param>
public readonly record struct AirPlayAudioFrame(ReadOnlyMemory<byte> Pcm, uint RtpTimestamp);


/// <summary>A PCM layout. Samples are always signed integers, little-endian, interleaved.</summary>
public sealed record AirPlayAudioFormat(int SampleRate, int Channels, int BitsPerSample)
{
    /// <summary>44.1 kHz, stereo, 16-bit - what AirPlay carries.</summary>
    public static AirPlayAudioFormat Default { get; } = new(44100, 2, 16);

    /// <summary>Bytes per sample frame (all channels).</summary>
    public int BytesPerFrame => this.Channels * this.BitsPerSample / 8;

    /// <summary>Bytes per second of audio.</summary>
    public int BytesPerSecond => this.SampleRate * this.BytesPerFrame;
}


/// <summary>Options for <see cref="IAirPlaySender.Connect"/>.</summary>
public sealed record AirPlayConnectOptions
{
    /// <summary>The device password, for devices with <see cref="AirPlayDevice.RequiresPassword"/>.</summary>
    public string? Password { get; init; }

    /// <summary>The volume to start at, 0 to 1. Leave null to keep the device's current volume.</summary>
    public double? Volume { get; init; }

    /// <summary>
    /// Force a protocol instead of letting the library choose from the advertisement. Mostly useful for
    /// testing against a receiver that advertises more than it accepts.
    /// </summary>
    public AirPlayProtocol? Protocol { get; init; }

    /// <summary>The name shown on the device as the sender. Defaults to the machine name.</summary>
    public string? SenderName { get; init; }

    /// <summary>How long to wait for the device to accept the session. Defaults to 10 seconds.</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(10);
}


/// <summary>Options for <see cref="IAirPlayReceiver.Start"/>.</summary>
public sealed record AirPlayReceiverOptions
{
    /// <summary>Creates options for a receiver called <paramref name="name"/>.</summary>
    public AirPlayReceiverOptions(string name) => this.Name = name;

    /// <summary>The name senders see.</summary>
    public string Name { get; init; }

    /// <summary>Require senders to enter this password. Null for none.</summary>
    public string? Password { get; init; }

    /// <summary>Play the audio on the device's speakers, or hand it to <see cref="IAirPlayIncomingSession.ReadAudio"/>.</summary>
    public AirPlayPlaybackMode Playback { get; init; } = AirPlayPlaybackMode.Automatic;

    /// <summary>What happens when a second sender connects while one is streaming.</summary>
    public AirPlaySessionPolicy WhenBusy { get; init; } = AirPlaySessionPolicy.Replace;

    /// <summary>How much audio to buffer before playing. Senders are told the same. Defaults to 2 seconds.</summary>
    public TimeSpan BufferLatency { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>The TCP port to listen on. 0 lets the OS pick.</summary>
    public int Port { get; init; }

    /// <summary>
    /// The 6-byte device id advertised to senders, as "AA:BB:CC:DD:EE:FF". Senders remember settings
    /// (volume, the password) per id. Null derives a stable one from <see cref="Name"/>.
    /// </summary>
    public string? DeviceId { get; init; }

    /// <summary>The model string advertised to senders.</summary>
    public string Model { get; init; } = "ShinyAirPlay1,1";
}


/// <summary>This app's long-term pairing identity.</summary>
/// <param name="PairingId">The identifier the device stores for this app.</param>
/// <param name="PublicKey">The Ed25519 public key (32 bytes).</param>
/// <param name="PrivateKey">The Ed25519 private key seed (32 bytes).</param>
public sealed record AirPlayControllerIdentity(string PairingId, byte[] PublicKey, byte[] PrivateKey);


/// <summary>A device's long-term identity, stored after <see cref="IAirPlaySender.Pair"/>.</summary>
/// <param name="DeviceId">The <see cref="AirPlayDevice.Id"/>.</param>
/// <param name="DevicePairingId">The identifier the device paired as.</param>
/// <param name="DevicePublicKey">The device's Ed25519 public key (32 bytes).</param>
public sealed record AirPlayPairingCredentials(string DeviceId, string DevicePairingId, byte[] DevicePublicKey);
