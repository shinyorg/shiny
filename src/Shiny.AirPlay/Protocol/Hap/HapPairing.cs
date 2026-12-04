using System.Security.Cryptography;
using System.Text;
using Shiny.AirPlay.Protocol.Crypto;
using Shiny.AirPlay.Protocol.Rtsp;

namespace Shiny.AirPlay.Protocol.Hap;


/// <summary>
/// HomeKit pairing over the AirPlay RTSP connection: transient pair-setup (SRP with PIN 3939, no long-term
/// keys), PIN pair-setup (M1-M6, exchanges long-term Ed25519 keys) and pair-verify (X25519 + Ed25519).
/// </summary>
internal static class HapPairing
{
    const string TransientPin = "3939";
    const string SetupUser = "Pair-Setup";
    const byte FlagTransient = 0x10;


    /// <summary>Transient pair-setup. Returns the shared secret the session keys derive from.</summary>
    public static async Task<byte[]> TransientSetup(RtspClient rtsp, CancellationToken ct)
    {
        var srp = new SrpClient(SetupUser, TransientPin);
        var m2 = await Post(rtsp, "/pair-setup", "4", Tlv8.Encode(
            (TlvType.Method, [0]),
            (TlvType.State, [1]),
            (TlvType.Flags, [FlagTransient])
        ), 2, ct).ConfigureAwait(false);

        await SrpExchange(rtsp, srp, m2, "4", ct).ConfigureAwait(false);
        return srp.SessionKey;
    }


    /// <summary>
    /// Full pair-setup with the PIN the device shows. Returns the device's long-term identity to store.
    /// </summary>
    public static async Task<AirPlayPairingCredentials> PinSetup(
        RtspClient rtsp,
        string deviceId,
        AirPlayControllerIdentity identity,
        Func<CancellationToken, Task<string?>> pinProvider,
        CancellationToken ct
    )
    {
        // makes the device show its PIN
        await rtsp.Send(RtspMessage.Request("POST", "/pair-pin-start"), ct).ConfigureAwait(false);

        var m2 = await Post(rtsp, "/pair-setup", "3", Tlv8.Encode(
            (TlvType.Method, [0]),
            (TlvType.State, [1])
        ), 2, ct).ConfigureAwait(false);

        var pin = await pinProvider(ct).ConfigureAwait(false);
        if (String.IsNullOrWhiteSpace(pin))
            throw new OperationCanceledException("Pairing was cancelled - no PIN was entered");

        var srp = new SrpClient(SetupUser, pin.Trim());
        await SrpExchange(rtsp, srp, m2, "3", ct).ConfigureAwait(false);
        var k = srp.SessionKey;

        // M5 - our long-term identity, signed and encrypted
        var controllerX = Hkdf.Sha512(k, "Pair-Setup-Controller-Sign-Salt", "Pair-Setup-Controller-Sign-Info", 32);
        var pairingId = Encoding.UTF8.GetBytes(identity.PairingId);
        var signature = Ed25519.Sign(Concat(controllerX, pairingId, identity.PublicKey), identity.PrivateKey);
        var sub = Tlv8.Encode(
            (TlvType.Identifier, pairingId),
            (TlvType.PublicKey, identity.PublicKey),
            (TlvType.Signature, signature)
        );
        var encryptKey = Hkdf.Sha512(k, "Pair-Setup-Encrypt-Salt", "Pair-Setup-Encrypt-Info", 32);
        var encrypted = ChaCha20Poly1305Cipher.Encrypt(encryptKey, ChaCha20Poly1305Cipher.Nonce("PS-Msg05"), sub, ReadOnlySpan<byte>.Empty);

        var m6 = await Post(rtsp, "/pair-setup", "3", Tlv8.Encode(
            (TlvType.State, [5]),
            (TlvType.EncryptedData, encrypted)
        ), 6, ct).ConfigureAwait(false);

        var m6Encrypted = Require(m6, TlvType.EncryptedData, "M6");
        byte[] m6Plain;
        try
        {
            m6Plain = ChaCha20Poly1305Cipher.Decrypt(encryptKey, ChaCha20Poly1305Cipher.Nonce("PS-Msg06"), m6Encrypted, ReadOnlySpan<byte>.Empty);
        }
        catch (CryptographicException ex)
        {
            throw new AirPlayAuthenticationException("The device's pairing reply could not be decrypted", ex);
        }

        var accessory = Tlv8.Decode(m6Plain);
        var accessoryId = Require(accessory, TlvType.Identifier, "M6 identifier");
        var accessoryKey = Require(accessory, TlvType.PublicKey, "M6 public key");
        var accessorySignature = Require(accessory, TlvType.Signature, "M6 signature");
        var accessoryX = Hkdf.Sha512(k, "Pair-Setup-Accessory-Sign-Salt", "Pair-Setup-Accessory-Sign-Info", 32);

        if (!Ed25519.Verify(accessorySignature, Concat(accessoryX, accessoryId, accessoryKey), accessoryKey))
            throw new AirPlayAuthenticationException("The device's pairing signature did not verify");

        return new AirPlayPairingCredentials(deviceId, Encoding.UTF8.GetString(accessoryId), accessoryKey);
    }


    /// <summary>Pair-verify with stored credentials. Returns the shared secret the session keys derive from.</summary>
    public static async Task<byte[]> Verify(
        RtspClient rtsp,
        AirPlayControllerIdentity identity,
        AirPlayPairingCredentials credentials,
        CancellationToken ct
    )
    {
        var (ephemeralPrivate, ephemeralPublic) = X25519.GenerateKeyPair();
        var m2 = await Post(rtsp, "/pair-verify", "3", Tlv8.Encode(
            (TlvType.State, [1]),
            (TlvType.PublicKey, ephemeralPublic)
        ), 2, ct).ConfigureAwait(false);

        var accessoryEphemeral = Require(m2, TlvType.PublicKey, "verify M2 public key");
        var shared = X25519.SharedSecret(ephemeralPrivate, accessoryEphemeral);
        var key = Hkdf.Sha512(shared, "Pair-Verify-Encrypt-Salt", "Pair-Verify-Encrypt-Info", 32);

        byte[] m2Plain;
        try
        {
            m2Plain = ChaCha20Poly1305Cipher.Decrypt(key, ChaCha20Poly1305Cipher.Nonce("PV-Msg02"), Require(m2, TlvType.EncryptedData, "verify M2 data"), ReadOnlySpan<byte>.Empty);
        }
        catch (CryptographicException ex)
        {
            throw new AirPlayAuthenticationException("The device's verify reply could not be decrypted", ex);
        }

        var sub = Tlv8.Decode(m2Plain);
        var accessoryId = Require(sub, TlvType.Identifier, "verify M2 identifier");
        var accessorySignature = Require(sub, TlvType.Signature, "verify M2 signature");

        if (Encoding.UTF8.GetString(accessoryId) != credentials.DevicePairingId)
            throw new AirPlayAuthenticationException("The device answered with a different pairing identity - pair it again");

        if (!Ed25519.Verify(accessorySignature, Concat(accessoryEphemeral, accessoryId, ephemeralPublic), credentials.DevicePublicKey))
            throw new AirPlayAuthenticationException("The device's verify signature did not match the stored pairing - pair it again");

        var pairingId = Encoding.UTF8.GetBytes(identity.PairingId);
        var signature = Ed25519.Sign(Concat(ephemeralPublic, pairingId, accessoryEphemeral), identity.PrivateKey);
        var encrypted = ChaCha20Poly1305Cipher.Encrypt(key, ChaCha20Poly1305Cipher.Nonce("PV-Msg03"), Tlv8.Encode(
            (TlvType.Identifier, pairingId),
            (TlvType.Signature, signature)
        ), ReadOnlySpan<byte>.Empty);

        await Post(rtsp, "/pair-verify", "3", Tlv8.Encode(
            (TlvType.State, [3]),
            (TlvType.EncryptedData, encrypted)
        ), 4, ct).ConfigureAwait(false);

        return shared;
    }


    /// <summary>RTSP control channel keys, from the sender's side.</summary>
    public static (byte[] Write, byte[] Read) ControlKeys(byte[] shared) => (
        Hkdf.Sha512(shared, "Control-Salt", "Control-Write-Encryption-Key", 32),
        Hkdf.Sha512(shared, "Control-Salt", "Control-Read-Encryption-Key", 32)
    );


    /// <summary>Event channel keys, from the sender's side (the device writes with its "write" key).</summary>
    public static (byte[] Write, byte[] Read) EventKeys(byte[] shared) => (
        Hkdf.Sha512(shared, "Events-Salt", "Events-Read-Encryption-Key", 32),
        Hkdf.Sha512(shared, "Events-Salt", "Events-Write-Encryption-Key", 32)
    );


    static async Task SrpExchange(RtspClient rtsp, SrpClient srp, Dictionary<byte, byte[]> m2, string hkp, CancellationToken ct)
    {
        var salt = Require(m2, TlvType.Salt, "M2 salt");
        var serverKey = Require(m2, TlvType.PublicKey, "M2 public key");
        srp.ProcessChallenge(salt, serverKey);

        var m4 = await Post(rtsp, "/pair-setup", hkp, Tlv8.Encode(
            (TlvType.State, [3]),
            (TlvType.PublicKey, srp.PublicKey),
            (TlvType.Proof, srp.Proof)
        ), 4, ct).ConfigureAwait(false);

        if (!srp.VerifyServerProof(Require(m4, TlvType.Proof, "M4 proof")))
            throw new AirPlayAuthenticationException("The device's SRP proof did not verify");
    }


    static async Task<Dictionary<byte, byte[]>> Post(RtspClient rtsp, string path, string hkp, byte[] body, byte expectedState, CancellationToken ct)
    {
        var request = RtspMessage.Request("POST", path).WithBody(body, "application/octet-stream");
        request.Headers["X-Apple-HKP"] = hkp;

        var response = await rtsp.Send(request, ct, throwOnError: false).ConfigureAwait(false);
        if (response.StatusCode == 403)
            throw new AirPlayAccessDeniedException("The device refuses AirPlay from this sender - its access is limited (a Mac set to 'Current User', or an Apple TV / HomePod limited to people sharing its home)");

        if (response.StatusCode == 470)
            throw new AirPlayAuthenticationException($"The device refused {path} (470) - it needs a PIN");

        if (!response.IsSuccess)
            throw new AirPlayException($"POST {path} failed - {response.StatusCode} {response.ReasonPhrase}");

        var tlv = Tlv8.Decode(response.Body);
        if (tlv.TryGetValue(TlvType.Error, out var error) && error.Length > 0)
        {
            throw error[0] switch
            {
                2 => new AirPlayAuthenticationException($"Pairing failed at {path} - wrong PIN or the device needs a PIN"),
                3 => new AirPlayAuthenticationException("The device is backing off pairing attempts - wait and try again"),
                5 => new AirPlayAuthenticationException("The device has no room for another pairing"),
                6 => new AirPlayAuthenticationException("The device stopped accepting pairing attempts - restart it"),
                7 => new AirPlayAuthenticationException("The device is busy pairing with someone else"),
                _ => new AirPlayAuthenticationException($"Pairing failed at {path} - error {error[0]}")
            };
        }

        if (tlv.TryGetValue(TlvType.State, out var state) && state.Length > 0 && state[0] != expectedState)
            throw new AirPlayException($"Unexpected pairing state {state[0]} (wanted {expectedState})");

        return tlv;
    }


    static byte[] Require(Dictionary<byte, byte[]> tlv, byte type, string what)
        => tlv.TryGetValue(type, out var value) ? value : throw new AirPlayException($"The device's pairing reply had no {what}");


    static byte[] Concat(params byte[][] parts)
    {
        var result = new byte[parts.Sum(x => x.Length)];
        var offset = 0;
        foreach (var part in parts)
        {
            part.CopyTo(result, offset);
            offset += part.Length;
        }
        return result;
    }
}
