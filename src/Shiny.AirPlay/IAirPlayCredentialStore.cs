namespace Shiny.AirPlay;


/// <summary>
/// Keeps the long-term keys from <see cref="IAirPlaySender.Pair"/>.
/// </summary>
/// <remarks>
/// The default store writes a JSON file under the app's data directory. The file holds this app's
/// private signing key - replace the store with one backed by the keychain / keystore if that matters
/// to your app: <c>services.AddSingleton&lt;IAirPlayCredentialStore, MySecureStore&gt;()</c> before
/// <c>AddAirPlaySender()</c>.
/// </remarks>
public interface IAirPlayCredentialStore
{
    /// <summary>This app's own pairing identity, created on first use.</summary>
    Task<AirPlayControllerIdentity> GetOrCreateIdentity(CancellationToken ct = default);

    /// <summary>The stored pairing for a device id, or null.</summary>
    Task<AirPlayPairingCredentials?> Get(string deviceId, CancellationToken ct = default);

    /// <summary>Stores (or replaces) the pairing for a device.</summary>
    Task Set(AirPlayPairingCredentials credentials, CancellationToken ct = default);

    /// <summary>Removes the pairing for a device id.</summary>
    Task Remove(string deviceId, CancellationToken ct = default);
}
