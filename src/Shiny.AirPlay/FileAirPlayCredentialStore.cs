using System.Security.Cryptography;
using System.Text.Json;
using Shiny.AirPlay.Protocol.Crypto;

namespace Shiny.AirPlay;


/// <summary>
/// Stores the pairing identity and paired devices as JSON in the app's data directory. Written with
/// Utf8JsonWriter / read with JsonDocument so nothing depends on reflection-based serialization. The file holds the
/// controller's private key, so on Unix it is owner-only (0600, in a 0700 folder).
/// </summary>
internal sealed class FileAirPlayCredentialStore : IAirPlayCredentialStore
{
    const UnixFileMode OwnerOnlyFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    const UnixFileMode OwnerOnlyDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    readonly string path;
    readonly SemaphoreSlim gate = new(1, 1);
    State? state;


    public FileAirPlayCredentialStore(IPlatform platform)
        : this(Path.Combine(platform.AppData.FullName, "shiny-airplay", "credentials.json")) { }


    internal FileAirPlayCredentialStore(string path) => this.path = path;


    sealed class State
    {
        public AirPlayControllerIdentity? Identity;
        public Dictionary<string, AirPlayPairingCredentials> Devices = new(StringComparer.OrdinalIgnoreCase);
    }


    public async Task<AirPlayControllerIdentity> GetOrCreateIdentity(CancellationToken ct = default)
    {
        await this.gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var state = this.Load();
            if (state.Identity == null)
            {
                var seed = RandomNumberGenerator.GetBytes(32);
                state.Identity = new AirPlayControllerIdentity(Guid.NewGuid().ToString().ToUpperInvariant(), Ed25519.PublicKeyFromSeed(seed), seed);
                this.Save(state);
            }
            return state.Identity;
        }
        finally
        {
            this.gate.Release();
        }
    }


    public async Task<AirPlayPairingCredentials?> Get(string deviceId, CancellationToken ct = default)
    {
        await this.gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return this.Load().Devices.TryGetValue(deviceId, out var c) ? c : null;
        }
        finally
        {
            this.gate.Release();
        }
    }


    public async Task Set(AirPlayPairingCredentials credentials, CancellationToken ct = default)
    {
        await this.gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var state = this.Load();
            state.Devices[credentials.DeviceId] = credentials;
            this.Save(state);
        }
        finally
        {
            this.gate.Release();
        }
    }


    public async Task Remove(string deviceId, CancellationToken ct = default)
    {
        await this.gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var state = this.Load();
            if (state.Devices.Remove(deviceId))
                this.Save(state);
        }
        finally
        {
            this.gate.Release();
        }
    }


    State Load()
    {
        if (this.state != null)
            return this.state;

        var loaded = new State();
        if (File.Exists(this.path))
        {
            // files written by earlier versions were created with the default (often world-readable) mode
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(this.path, OwnerOnlyFile);

            using var doc = JsonDocument.Parse(File.ReadAllBytes(this.path));
            var root = doc.RootElement;
            if (root.TryGetProperty("identity", out var id))
            {
                loaded.Identity = new AirPlayControllerIdentity(
                    id.GetProperty("pairingId").GetString()!,
                    id.GetProperty("publicKey").GetBytesFromBase64(),
                    id.GetProperty("privateKey").GetBytesFromBase64()
                );
            }
            if (root.TryGetProperty("devices", out var devices))
            {
                foreach (var d in devices.EnumerateArray())
                {
                    var c = new AirPlayPairingCredentials(
                        d.GetProperty("deviceId").GetString()!,
                        d.GetProperty("pairingId").GetString()!,
                        d.GetProperty("publicKey").GetBytesFromBase64()
                    );
                    loaded.Devices[c.DeviceId] = c;
                }
            }
        }
        this.state = loaded;
        return loaded;
    }


    void Save(State state)
    {
        var directory = Path.GetDirectoryName(this.path)!;
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(directory);
        else
            Directory.CreateDirectory(directory, OwnerOnlyDirectory);

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            if (state.Identity != null)
            {
                writer.WriteStartObject("identity");
                writer.WriteString("pairingId", state.Identity.PairingId);
                writer.WriteBase64String("publicKey", state.Identity.PublicKey);
                writer.WriteBase64String("privateKey", state.Identity.PrivateKey);
                writer.WriteEndObject();
            }
            writer.WriteStartArray("devices");
            foreach (var c in state.Devices.Values)
            {
                writer.WriteStartObject();
                writer.WriteString("deviceId", c.DeviceId);
                writer.WriteString("pairingId", c.DevicePairingId);
                writer.WriteBase64String("publicKey", c.DevicePublicKey);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        var temp = this.path + ".tmp";
        File.Delete(temp);   // the create mode below only applies to a new file
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = OwnerOnlyFile;

        using (var file = new FileStream(temp, options))
            stream.WriteTo(file);

        File.Move(temp, this.path, overwrite: true);
    }
}
