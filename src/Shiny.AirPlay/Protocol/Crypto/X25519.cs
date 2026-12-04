using System.Security.Cryptography;
using F = Shiny.AirPlay.Protocol.Crypto.Curve25519Field;

namespace Shiny.AirPlay.Protocol.Crypto;


/// <summary>
/// X25519 Diffie-Hellman (RFC 7748), managed so it works on every target (the BCL has no Curve25519 on iOS,
/// Android or older Windows). The Montgomery ladder is a port of TweetNaCl's <c>crypto_scalarmult</c>.
/// </summary>
internal static class X25519
{
    public const int KeySize = 32;

    static readonly long[] A24 = F.Create(0xDB41, 1); // 121665
    static readonly byte[] BasePoint = CreateBasePoint();


    public static (byte[] PrivateKey, byte[] PublicKey) GenerateKeyPair()
    {
        var privateKey = RandomNumberGenerator.GetBytes(KeySize);
        return (privateKey, PublicKey(privateKey));
    }


    public static byte[] PublicKey(ReadOnlySpan<byte> privateKey32)
    {
        var result = new byte[KeySize];
        ScalarMult(result, privateKey32, BasePoint);
        return result;
    }


    /// <summary>
    /// The shared secret X25519(privateKey, peerPublicKey). Throws <see cref="CryptographicException"/> when the
    /// result is all zeros - the peer sent a small-order point (RFC 7748 §6.1).
    /// </summary>
    public static byte[] SharedSecret(ReadOnlySpan<byte> privateKey32, ReadOnlySpan<byte> peerPublicKey32)
    {
        if (peerPublicKey32.Length != KeySize)
            throw new ArgumentException("An X25519 public key is 32 bytes", nameof(peerPublicKey32));

        var result = new byte[KeySize];
        ScalarMult(result, privateKey32, peerPublicKey32);

        var any = 0;
        for (var i = 0; i < KeySize; i++)
            any |= result[i];

        if (any == 0)
            throw new CryptographicException("X25519 produced an all-zero shared secret (small-order public key)");

        return result;
    }


    /// <summary>The raw RFC 7748 X25519(k, u) function, with no all-zero check.</summary>
    internal static void ScalarMult(Span<byte> q, ReadOnlySpan<byte> n, ReadOnlySpan<byte> p)
    {
        if (n.Length != KeySize)
            throw new ArgumentException("An X25519 private key is 32 bytes", nameof(n));
        if (p.Length != KeySize)
            throw new ArgumentException("An X25519 u-coordinate is 32 bytes", nameof(p));

        Span<byte> z = stackalloc byte[KeySize];
        n.CopyTo(z);
        z[31] = (byte)((n[31] & 127) | 64);
        z[0] &= 248;

        var x = F.Create();
        F.Unpack(x, p);

        var a = F.Create();
        var b = F.Create();
        var c = F.Create();
        var d = F.Create();
        var e = F.Create();
        var f = F.Create();
        F.Set(b, x);
        a[0] = 1;
        d[0] = 1;

        for (var i = 254; i >= 0; --i)
        {
            long r = (z[i >> 3] >> (i & 7)) & 1;
            F.Select(a, b, r);
            F.Select(c, d, r);
            F.Add(e, a, c);
            F.Sub(a, a, c);
            F.Add(c, b, d);
            F.Sub(b, b, d);
            F.Square(d, e);
            F.Square(f, a);
            F.Mul(a, c, a);
            F.Mul(c, b, e);
            F.Add(e, a, c);
            F.Sub(a, a, c);
            F.Square(b, a);
            F.Sub(c, d, f);
            F.Mul(a, c, A24);
            F.Add(a, a, d);
            F.Mul(c, c, a);
            F.Mul(a, d, f);
            F.Mul(d, b, x);
            F.Square(b, e);
            F.Select(a, b, r);
            F.Select(c, d, r);
        }

        F.Invert(c, c);
        F.Mul(a, a, c);
        F.Pack(q, a);
        z.Clear();
    }


    static byte[] CreateBasePoint()
    {
        var point = new byte[KeySize];
        point[0] = 9;
        return point;
    }
}
