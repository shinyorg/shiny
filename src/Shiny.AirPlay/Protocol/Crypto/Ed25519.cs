using System.Security.Cryptography;
using F = Shiny.AirPlay.Protocol.Crypto.Curve25519Field;

namespace Shiny.AirPlay.Protocol.Crypto;


/// <summary>
/// Ed25519 signatures (RFC 8032, pure Ed25519 - no context, no prehash), managed so it works on every target. A port
/// of TweetNaCl's <c>crypto_sign</c> / <c>crypto_sign_open</c> (public domain) over extended twisted Edwards
/// coordinates, keyed by the 32-byte seed ("secret key" in RFC 8032 terms) rather than NaCl's 64-byte form.
/// </summary>
internal static class Ed25519
{
    public const int SeedSize = 32;
    public const int PublicKeySize = 32;
    public const int SignatureSize = 64;

    static readonly long[] D2 = F.Create(0xf159, 0x26b2, 0x9b94, 0xebd6, 0xb156, 0x8283, 0x149a, 0x00e0, 0xd130, 0xeef3, 0x80f2, 0x198e, 0xfce7, 0x56df, 0xd9dc, 0x2406);
    static readonly long[] D = F.Create(0x78a3, 0x1359, 0x4dca, 0x75eb, 0xd8ab, 0x4141, 0x0a4d, 0x0070, 0xe898, 0x7779, 0x4079, 0x8cc7, 0xfe73, 0x2b6f, 0x6cee, 0x5203);
    static readonly long[] X = F.Create(0xd51a, 0x8f25, 0x2d60, 0xc956, 0xa7b2, 0x9525, 0xc760, 0x692c, 0xdc5c, 0xfdd6, 0xe231, 0xc0a4, 0x53fe, 0xcd6e, 0x36d3, 0x2169);
    static readonly long[] Y = F.Create(0x6658, 0x6666, 0x6666, 0x6666, 0x6666, 0x6666, 0x6666, 0x6666, 0x6666, 0x6666, 0x6666, 0x6666, 0x6666, 0x6666, 0x6666, 0x6666);
    static readonly long[] SqrtM1 = F.Create(0xa0b0, 0x4a0e, 0x1b27, 0xc4ee, 0xe478, 0xad2f, 0x1806, 0x2f43, 0xd7a7, 0x3dfb, 0x0099, 0x2b4d, 0xdf0b, 0x4fc1, 0x2480, 0x2b83);

    // the group order L = 2^252 + 27742317777372353535851937790883648493, little-endian bytes
    static readonly long[] L =
    [
        0xed, 0xd3, 0xf5, 0x5c, 0x1a, 0x63, 0x12, 0x58, 0xd6, 0x9c, 0xf7, 0xa2, 0xde, 0xf9, 0xde, 0x14,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x10
    ];


    public static byte[] PublicKeyFromSeed(ReadOnlySpan<byte> seed32)
    {
        CheckSeed(seed32);
        Span<byte> d = stackalloc byte[64];
        ExpandSeed(seed32, d);

        var p = NewPoint();
        ScalarBase(p, d[..32]);

        var pk = new byte[PublicKeySize];
        Pack(pk, p);
        d.Clear();
        return pk;
    }


    public static byte[] Sign(ReadOnlySpan<byte> message, ReadOnlySpan<byte> seed32)
    {
        CheckSeed(seed32);
        Span<byte> d = stackalloc byte[64];
        ExpandSeed(seed32, d);

        var p = NewPoint();
        ScalarBase(p, d[..32]);
        Span<byte> pk = stackalloc byte[PublicKeySize];
        Pack(pk, p);

        // r = H(prefix || M) mod L
        Span<byte> r = stackalloc byte[64];
        using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA512))
        {
            hash.AppendData(d[32..]);
            hash.AppendData(message);
            hash.GetHashAndReset(r);
        }
        Reduce(r);

        var signature = new byte[SignatureSize];
        ScalarBase(p, r[..32]);
        Pack(signature, p);

        // k = H(R || A || M) mod L
        Span<byte> h = stackalloc byte[64];
        using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA512))
        {
            hash.AppendData(signature.AsSpan(0, 32));
            hash.AppendData(pk);
            hash.AppendData(message);
            hash.GetHashAndReset(h);
        }
        Reduce(h);

        // S = (r + k * s) mod L
        Span<long> x = stackalloc long[64];
        x.Clear();
        for (var i = 0; i < 32; i++)
            x[i] = r[i];

        for (var i = 0; i < 32; i++)
        {
            for (var j = 0; j < 32; j++)
                x[i + j] += h[i] * (long)d[j];
        }
        ModL(signature.AsSpan(32), x);

        d.Clear();
        r.Clear();
        return signature;
    }


    public static bool Verify(ReadOnlySpan<byte> signature64, ReadOnlySpan<byte> message, ReadOnlySpan<byte> publicKey32)
    {
        if (signature64.Length != SignatureSize || publicKey32.Length != PublicKeySize)
            return false;

        // reject a non-canonical S (>= L) - RFC 8032 §5.1.7 step 1, and it stops signature malleability
        if (!IsCanonicalScalar(signature64[32..]))
            return false;

        var q = NewPoint();
        if (!UnpackNegative(q, publicKey32))
            return false;

        Span<byte> h = stackalloc byte[64];
        using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA512))
        {
            hash.AppendData(signature64[..32]);
            hash.AppendData(publicKey32);
            hash.AppendData(message);
            hash.GetHashAndReset(h);
        }
        Reduce(h);

        // R' = [S]B - [k]A, which must encode to R
        var p = NewPoint();
        ScalarMult(p, q, h[..32]);
        ScalarBase(q, signature64[32..]);
        Add(p, q);

        Span<byte> t = stackalloc byte[32];
        Pack(t, p);
        return CryptographicOperations.FixedTimeEquals(t, signature64[..32]);
    }


    static void CheckSeed(ReadOnlySpan<byte> seed)
    {
        if (seed.Length != SeedSize)
            throw new ArgumentException("An Ed25519 seed is 32 bytes", nameof(seed));
    }


    static void ExpandSeed(ReadOnlySpan<byte> seed, Span<byte> d)
    {
        SHA512.HashData(seed, d);
        d[0] &= 248;
        d[31] &= 127;
        d[31] |= 64;
    }


    static bool IsCanonicalScalar(ReadOnlySpan<byte> s)
    {
        // compare little-endian s against L from the most significant byte down
        for (var i = 31; i >= 0; i--)
        {
            if (s[i] < L[i])
                return true;
            if (s[i] > L[i])
                return false;
        }
        return false; // s == L
    }


    static long[][] NewPoint() => [F.Create(), F.Create(), F.Create(), F.Create()];


    static void Add(long[][] p, long[][] q)
    {
        var a = F.Create();
        var b = F.Create();
        var c = F.Create();
        var d = F.Create();
        var t = F.Create();
        var e = F.Create();
        var f = F.Create();
        var g = F.Create();
        var h = F.Create();

        F.Sub(a, p[1], p[0]);
        F.Sub(t, q[1], q[0]);
        F.Mul(a, a, t);
        F.Add(b, p[0], p[1]);
        F.Add(t, q[0], q[1]);
        F.Mul(b, b, t);
        F.Mul(c, p[3], q[3]);
        F.Mul(c, c, D2);
        F.Mul(d, p[2], q[2]);
        F.Add(d, d, d);
        F.Sub(e, b, a);
        F.Sub(f, d, c);
        F.Add(g, d, c);
        F.Add(h, b, a);

        F.Mul(p[0], e, f);
        F.Mul(p[1], h, g);
        F.Mul(p[2], g, f);
        F.Mul(p[3], e, h);
    }


    static void ConditionalSwap(long[][] p, long[][] q, long b)
    {
        for (var i = 0; i < 4; i++)
            F.Select(p[i], q[i], b);
    }


    static void Pack(Span<byte> r, long[][] p)
    {
        var tx = F.Create();
        var ty = F.Create();
        var zi = F.Create();
        F.Invert(zi, p[2]);
        F.Mul(tx, p[0], zi);
        F.Mul(ty, p[1], zi);
        F.Pack(r, ty);
        r[31] ^= (byte)(F.Parity(tx) << 7);
    }


    static void ScalarMult(long[][] p, long[][] q, ReadOnlySpan<byte> s)
    {
        F.Set(p[0], F.Create());
        F.Set(p[1], F.Create(1));
        F.Set(p[2], F.Create(1));
        F.Set(p[3], F.Create());

        for (var i = 255; i >= 0; --i)
        {
            long b = (s[i / 8] >> (i & 7)) & 1;
            ConditionalSwap(p, q, b);
            Add(q, p);
            Add(p, p);
            ConditionalSwap(p, q, b);
        }
    }


    static void ScalarBase(long[][] p, ReadOnlySpan<byte> s)
    {
        var q = NewPoint();
        F.Set(q[0], X);
        F.Set(q[1], Y);
        F.Set(q[2], F.Create(1));
        F.Mul(q[3], X, Y);
        ScalarMult(p, q, s);
    }


    static void ModL(Span<byte> r, Span<long> x)
    {
        long carry;
        for (var i = 63; i >= 32; --i)
        {
            carry = 0;
            var j = i - 32;
            for (; j < i - 12; ++j)
            {
                x[j] += carry - 16 * x[i] * L[j - (i - 32)];
                carry = (x[j] + 128) >> 8;
                x[j] -= carry << 8;
            }
            x[j] += carry;
            x[i] = 0;
        }

        carry = 0;
        for (var j = 0; j < 32; j++)
        {
            x[j] += carry - (x[31] >> 4) * L[j];
            carry = x[j] >> 8;
            x[j] &= 255;
        }

        for (var j = 0; j < 32; j++)
            x[j] -= carry * L[j];

        for (var i = 0; i < 32; i++)
        {
            x[i + 1] += x[i] >> 8;
            r[i] = (byte)(x[i] & 255);
        }
    }


    /// <summary>Reduces a 64-byte little-endian value mod L, leaving the result in the first 32 bytes.</summary>
    static void Reduce(Span<byte> r)
    {
        Span<long> x = stackalloc long[64];
        for (var i = 0; i < 64; i++)
            x[i] = r[i];

        r.Clear();
        ModL(r, x);
    }


    /// <summary>Decodes a public key into the negated point -A. False when the bytes are not a curve point.</summary>
    static bool UnpackNegative(long[][] r, ReadOnlySpan<byte> p)
    {
        var t = F.Create();
        var chk = F.Create();
        var num = F.Create();
        var den = F.Create();
        var den2 = F.Create();
        var den4 = F.Create();
        var den6 = F.Create();

        F.Set(r[2], F.Create(1));
        F.Unpack(r[1], p);
        F.Square(num, r[1]);
        F.Mul(den, num, D);
        F.Sub(num, num, r[2]);
        F.Add(den, r[2], den);

        F.Square(den2, den);
        F.Square(den4, den2);
        F.Mul(den6, den4, den2);
        F.Mul(t, den6, num);
        F.Mul(t, t, den);

        F.Pow2523(t, t);
        F.Mul(t, t, num);
        F.Mul(t, t, den);
        F.Mul(t, t, den);
        F.Mul(r[0], t, den);

        F.Square(chk, r[0]);
        F.Mul(chk, chk, den);
        if (F.NotEqual(chk, num) != 0)
            F.Mul(r[0], r[0], SqrtM1);

        F.Square(chk, r[0]);
        F.Mul(chk, chk, den);
        if (F.NotEqual(chk, num) != 0)
            return false;

        if (F.Parity(r[0]) == (p[31] >> 7))
            F.Sub(r[0], F.Create(), r[0]);

        F.Mul(r[3], r[0], r[1]);
        return true;
    }
}
