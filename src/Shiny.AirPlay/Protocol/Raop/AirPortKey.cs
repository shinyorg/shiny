using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Security.Cryptography;

namespace Shiny.AirPlay.Protocol.Raop;


/// <summary>
/// The AirPort Express RSA key that AirPlay 1 (RAOP) uses for the <c>rsaaeskey</c> SDP attribute
/// (the sender encrypts the stream's AES key to it) and the <c>Apple-Challenge</c> /
/// <c>Apple-Response</c> handshake (the receiver proves it holds the private key).
/// </summary>
internal static class AirPortKey
{
    /// <summary>Modulus size in bytes (2048-bit key).</summary>
    public const int KeySizeBytes = 256;

    // The AirPort Express private key, extracted from the device's firmware in 2011 and embedded by
    // every open-source AirPlay 1 receiver. Copied verbatim from shairport-sync
    // (https://github.com/mikebrady/shairport-sync, common.c, `super_secret_key`, at commit
    // 7ce90d89529dd760488f20592a7cbff626672f6c); the same key appears in shairport, shairplay and
    // RPiPlay. It is a widely published interoperability constant, not a secret of this library.
    const string PrivateKeyPem =
        "-----BEGIN RSA PRIVATE KEY-----\n" +
        "MIIEpQIBAAKCAQEA59dE8qLieItsH1WgjrcFRKj6eUWqi+bGLOX1HL3U3GhC/j0Qg90u3sG/1CUt\n" +
        "wC5vOYvfDmFI6oSFXi5ELabWJmT2dKHzBJKa3k9ok+8t9ucRqMd6DZHJ2YCCLlDRKSKv6kDqnw4U\n" +
        "wPdpOMXziC/AMj3Z/lUVX1G7WSHCAWKf1zNS1eLvqr+boEjXuBOitnZ/bDzPHrTOZz0Dew0uowxf\n" +
        "/+sG+NCK3eQJVxqcaJ/vEHKIVd2M+5qL71yJQ+87X6oV3eaYvt3zWZYD6z5vYTcrtij2VZ9Zmni/\n" +
        "UAaHqn9JdsBWLUEpVviYnhimNVvYFZeCXg/IdTQ+x4IRdiXNv5hEewIDAQABAoIBAQDl8Axy9XfW\n" +
        "BLmkzkEiqoSwF0PsmVrPzH9KsnwLGH+QZlvjWd8SWYGN7u1507HvhF5N3drJoVU3O14nDY4TFQAa\n" +
        "LlJ9VM35AApXaLyY1ERrN7u9ALKd2LUwYhM7Km539O4yUFYikE2nIPscEsA5ltpxOgUGCY7b7ez5\n" +
        "NtD6nL1ZKauw7aNXmVAvmJTcuPxWmoktF3gDJKK2wxZuNGcJE0uFQEG4Z3BrWP7yoNuSK3dii2jm\n" +
        "lpPHr0O/KnPQtzI3eguhe0TwUem/eYSdyzMyVx/YpwkzwtYL3sR5k0o9rKQLtvLzfAqdBxBurciz\n" +
        "aaA/L0HIgAmOit1GJA2saMxTVPNhAoGBAPfgv1oeZxgxmotiCcMXFEQEWflzhWYTsXrhUIuz5jFu\n" +
        "a39GLS99ZEErhLdrwj8rDDViRVJ5skOp9zFvlYAHs0xh92ji1E7V/ysnKBfsMrPkk5KSKPrnjndM\n" +
        "oPdevWnVkgJ5jxFuNgxkOLMuG9i53B4yMvDTCRiIPMQ++N2iLDaRAoGBAO9v//mU8eVkQaoANf0Z\n" +
        "oMjW8CN4xwWA2cSEIHkd9AfFkftuv8oyLDCG3ZAf0vrhrrtkrfa7ef+AUb69DNggq4mHQAYBp7L+\n" +
        "k5DKzJrKuO0r+R0YbY9pZD1+/g9dVt91d6LQNepUE/yY2PP5CNoFmjedpLHMOPFdVgqDzDFxU8hL\n" +
        "AoGBANDrr7xAJbqBjHVwIzQ4To9pb4BNeqDndk5Qe7fT3+/H1njGaC0/rXE0Qb7q5ySgnsCb3DvA\n" +
        "cJyRM9SJ7OKlGt0FMSdJD5KG0XPIpAVNwgpXXH5MDJg09KHeh0kXo+QA6viFBi21y340NonnEfdf\n" +
        "54PX4ZGS/Xac1UK+pLkBB+zRAoGAf0AY3H3qKS2lMEI4bzEFoHeK3G895pDaK3TFBVmD7fV0Zhov\n" +
        "17fegFPMwOII8MisYm9ZfT2Z0s5Ro3s5rkt+nvLAdfC/PYPKzTLalpGSwomSNYJcB9HNMlmhkGzc\n" +
        "1JnLYT4iyUyx6pcZBmCd8bD0iwY/FzcgNDaUmbX9+XDvRA0CgYEAkE7pIPlE71qvfJQgoA9em0gI\n" +
        "LAuE4Pu13aKiJnfft7hIjbK+5kyb3TysZvoyDnb3HOKvInK7vXbKuU4ISgxB2bB3HcYzQMGsz1qJ\n" +
        "2gG0N5hvJpzwwhbhXqFKA4zaaSrw622wDniAK5MlIE0tIAKKP4yxNGjoD2QYjhBGuhvkWKY=\n" +
        "-----END RSA PRIVATE KEY-----\n";

    static readonly Lazy<RSAParameters> privateParameters = new(() =>
    {
        using var rsa = RSA.Create();
        rsa.ImportFromPem(PrivateKeyPem);
        return rsa.ExportParameters(true);
    });


    /// <summary>The AirPort Express private key (receiver side). The caller disposes it.</summary>
    public static RSA CreatePrivate()
    {
        var rsa = RSA.Create();
        rsa.ImportParameters(privateParameters.Value);
        return rsa;
    }


    /// <summary>The public half of the AirPort Express key (sender side). The caller disposes it.</summary>
    public static RSA CreatePublic()
    {
        var p = privateParameters.Value;
        var rsa = RSA.Create();
        rsa.ImportParameters(new RSAParameters { Modulus = p.Modulus, Exponent = p.Exponent });
        return rsa;
    }


    /// <summary>Sender: encrypts the stream's 16-byte AES key with RSA-OAEP (SHA-1) for the <c>rsaaeskey</c> attribute. Returns 256 bytes.</summary>
    public static byte[] EncryptAesKey(ReadOnlySpan<byte> aesKey16)
    {
        if (aesKey16.Length != 16)
            throw new ArgumentException("AES key must be 16 bytes", nameof(aesKey16));

        using var rsa = CreatePublic();
        return rsa.Encrypt(aesKey16.ToArray(), RSAEncryptionPadding.OaepSHA1);
    }


    /// <summary>Receiver: decrypts the <c>rsaaeskey</c> attribute (base64-decoded) back to the AES key.</summary>
    /// <exception cref="CryptographicException">The value was not encrypted to this key.</exception>
    public static byte[] DecryptAesKey(ReadOnlySpan<byte> rsaAesKey)
    {
        if (rsaAesKey.Length != KeySizeBytes)
            throw new CryptographicException($"rsaaeskey must be {KeySizeBytes} bytes, got {rsaAesKey.Length}");

        using var rsa = CreatePrivate();
        return rsa.Decrypt(rsaAesKey.ToArray(), RSAEncryptionPadding.OaepSHA1);
    }


    /// <summary>
    /// Receiver: the <c>Apple-Response</c> header value for a sender's <c>Apple-Challenge</c>.
    /// <paramref name="challenge"/> is the header value's ASCII bytes (base64, padding optional) or
    /// the already decoded 16 bytes; <paramref name="localAddress"/> is the address the sender
    /// connected to and <paramref name="hardwareAddress6"/> the 6-byte device id advertised in the
    /// RAOP service name.
    /// </summary>
    public static string SignChallenge(ReadOnlySpan<byte> challenge, IPAddress localAddress, ReadOnlySpan<byte> hardwareAddress6)
    {
        var message = BuildChallengeMessage(challenge, localAddress, hardwareAddress6);
        var padded = Pkcs1Type1Pad(message);

        var p = privateParameters.Value;
        var m = new BigInteger(padded, isUnsigned: true, isBigEndian: true);
        var n = new BigInteger(p.Modulus, isUnsigned: true, isBigEndian: true);
        var d = new BigInteger(p.D, isUnsigned: true, isBigEndian: true);
        var s = BigInteger.ModPow(m, d, n);

        return Convert.ToBase64String(ToFixedBigEndian(s)).TrimEnd('=');
    }


    /// <summary>
    /// Sender: checks a receiver's <c>Apple-Response</c> against the challenge we sent, the
    /// receiver's address and its hardware address. False for anything that does not verify.
    /// </summary>
    public static bool VerifyChallengeResponse(ReadOnlySpan<byte> challenge, IPAddress address, ReadOnlySpan<byte> hardwareAddress6, string response)
    {
        if (String.IsNullOrWhiteSpace(response))
            return false;

        byte[] expected;
        byte[] signature;
        try
        {
            expected = Pkcs1Type1Pad(BuildChallengeMessage(challenge, address, hardwareAddress6));
            signature = DecodeBase64Unpadded(response.Trim());
        }
        catch (FormatException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }

        if (signature.Length != KeySizeBytes)
            return false;

        var p = privateParameters.Value;
        var s = new BigInteger(signature, isUnsigned: true, isBigEndian: true);
        var n = new BigInteger(p.Modulus, isUnsigned: true, isBigEndian: true);
        if (s >= n)
            return false;

        var e = new BigInteger(p.Exponent, isUnsigned: true, isBigEndian: true);
        var recovered = ToFixedBigEndian(BigInteger.ModPow(s, e, n));
        return CryptographicOperations.FixedTimeEquals(recovered, expected);
    }


    /// <summary>
    /// challenge (16 bytes) || IP address (4 bytes for IPv4, including IPv4-mapped IPv6; 16 for IPv6)
    /// || hardware address (6 bytes), zero padded to at least 32 bytes.
    /// </summary>
    internal static byte[] BuildChallengeMessage(ReadOnlySpan<byte> challenge, IPAddress address, ReadOnlySpan<byte> hardwareAddress6)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (hardwareAddress6.Length != 6)
            throw new ArgumentException("Hardware address must be 6 bytes", nameof(hardwareAddress6));

        var raw = DecodeChallenge(challenge);
        var ip = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        var ipBytes = ip.GetAddressBytes();
        if (ip.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
            throw new ArgumentException("Address must be IPv4 or IPv6", nameof(address));

        var length = Math.Max(32, raw.Length + ipBytes.Length + 6);
        var message = new byte[length];
        raw.CopyTo(message, 0);
        ipBytes.CopyTo(message, raw.Length);
        hardwareAddress6.CopyTo(message.AsSpan(raw.Length + ipBytes.Length));
        return message;
    }


    // The Apple-Challenge header is 16 random bytes in base64 without '=' padding. Raw 16 bytes are
    // accepted too (a base64 header is 22 to 24 ASCII characters, never 16).
    static byte[] DecodeChallenge(ReadOnlySpan<byte> challenge)
    {
        if (challenge.Length == 16)
            return challenge.ToArray();

        var text = System.Text.Encoding.ASCII.GetString(challenge).Trim();
        byte[] raw;
        try
        {
            raw = DecodeBase64Unpadded(text);
        }
        catch (FormatException ex)
        {
            throw new ArgumentException("Apple-Challenge is not valid base64", nameof(challenge), ex);
        }

        if (raw.Length != 16)
            throw new ArgumentException($"Apple-Challenge must decode to 16 bytes, got {raw.Length}", nameof(challenge));

        return raw;
    }


    static byte[] DecodeBase64Unpadded(string value)
    {
        var text = value.TrimEnd('=');
        var padding = (4 - (text.Length % 4)) % 4;
        if (padding == 3)
            throw new FormatException("Invalid base64 length");

        return Convert.FromBase64String(text + new string('=', padding));
    }


    // EMSA-PKCS1-v1_5 block type 1 without a DigestInfo: 00 01 FF..FF 00 message
    static byte[] Pkcs1Type1Pad(ReadOnlySpan<byte> message)
    {
        if (message.Length > KeySizeBytes - 11)
            throw new ArgumentException("Message is too long to sign", nameof(message));

        var block = new byte[KeySizeBytes];
        block[1] = 0x01;
        var dataStart = KeySizeBytes - message.Length;
        block.AsSpan(2, dataStart - 3).Fill(0xFF);
        message.CopyTo(block.AsSpan(dataStart));
        return block;
    }


    static byte[] ToFixedBigEndian(BigInteger value)
    {
        var bytes = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        if (bytes.Length == KeySizeBytes)
            return bytes;

        var fixedBytes = new byte[KeySizeBytes];
        bytes.CopyTo(fixedBytes, KeySizeBytes - bytes.Length);
        return fixedBytes;
    }
}
