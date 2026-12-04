namespace Shiny.AirPlay.Protocol.Crypto;


/// <summary>
/// Arithmetic in GF(2^255 - 19) shared by <see cref="X25519"/> and <see cref="Ed25519"/>. A port of the field code in
/// TweetNaCl (public domain): an element is sixteen signed 16-bit limbs held in <c>long</c>s, little-endian. Every
/// operation runs the same instructions whatever the values (no secret-dependent branches or indexes). Speed is not
/// a goal - pairing does a handful of operations.
/// </summary>
internal static class Curve25519Field
{
    public const int Limbs = 16;

    public static long[] Create() => new long[Limbs];


    public static long[] Create(params long[] limbs)
    {
        var o = new long[Limbs];
        limbs.AsSpan().CopyTo(o);
        return o;
    }


    public static void Set(long[] o, long[] a) => a.AsSpan(0, Limbs).CopyTo(o);


    /// <summary>Propagates carries so every limb fits 16 bits again (2^256 wraps to 38).</summary>
    public static void Carry(Span<long> o)
    {
        for (var i = 0; i < Limbs; i++)
        {
            o[i] += 1L << 16;
            var c = o[i] >> 16;
            if (i < Limbs - 1)
                o[i + 1] += c - 1;
            else
                o[0] += 38 * (c - 1);

            o[i] -= c << 16;
        }
    }


    /// <summary>Swaps <paramref name="p"/> and <paramref name="q"/> when <paramref name="b"/> is 1, in constant time.</summary>
    public static void Select(long[] p, long[] q, long b)
    {
        var c = ~(b - 1);
        for (var i = 0; i < Limbs; i++)
        {
            var t = c & (p[i] ^ q[i]);
            p[i] ^= t;
            q[i] ^= t;
        }
    }


    /// <summary>Writes the canonical (fully reduced) 32-byte little-endian encoding.</summary>
    public static void Pack(Span<byte> o, long[] n)
    {
        var m = Create();
        var t = Create();
        Set(t, n);
        Carry(t);
        Carry(t);
        Carry(t);

        for (var j = 0; j < 2; j++)
        {
            m[0] = t[0] - 0xffed;
            for (var i = 1; i < 15; i++)
            {
                m[i] = t[i] - 0xffff - ((m[i - 1] >> 16) & 1);
                m[i - 1] &= 0xffff;
            }
            m[15] = t[15] - 0x7fff - ((m[14] >> 16) & 1);
            var b = (m[15] >> 16) & 1;
            m[14] &= 0xffff;
            Select(t, m, 1 - b);
        }

        for (var i = 0; i < Limbs; i++)
        {
            o[2 * i] = (byte)(t[i] & 0xff);
            o[2 * i + 1] = (byte)((t[i] >> 8) & 0xff);
        }
    }


    /// <summary>Reads a 32-byte little-endian value, ignoring the top bit (RFC 7748 §5).</summary>
    public static void Unpack(long[] o, ReadOnlySpan<byte> n)
    {
        for (var i = 0; i < Limbs; i++)
            o[i] = n[2 * i] + ((long)n[2 * i + 1] << 8);

        o[15] &= 0x7fff;
    }


    /// <summary>1 when the two elements differ, 0 when they are equal (compared on their canonical encodings).</summary>
    public static int NotEqual(long[] a, long[] b)
    {
        Span<byte> c = stackalloc byte[32];
        Span<byte> d = stackalloc byte[32];
        Pack(c, a);
        Pack(d, b);

        var diff = 0;
        for (var i = 0; i < 32; i++)
            diff |= c[i] ^ d[i];

        return (1 & ((diff - 1) >> 8)) ^ 1;
    }


    /// <summary>The low bit of the canonical encoding (the "sign" of x in Ed25519).</summary>
    public static byte Parity(long[] a)
    {
        Span<byte> d = stackalloc byte[32];
        Pack(d, a);
        return (byte)(d[0] & 1);
    }


    public static void Add(long[] o, long[] a, long[] b)
    {
        for (var i = 0; i < Limbs; i++)
            o[i] = a[i] + b[i];
    }


    public static void Sub(long[] o, long[] a, long[] b)
    {
        for (var i = 0; i < Limbs; i++)
            o[i] = a[i] - b[i];
    }


    public static void Mul(long[] o, long[] a, long[] b)
    {
        Span<long> t = stackalloc long[31];
        t.Clear();
        for (var i = 0; i < Limbs; i++)
        {
            for (var j = 0; j < Limbs; j++)
                t[i + j] += a[i] * b[j];
        }

        for (var i = 0; i < 15; i++)
            t[i] += 38 * t[i + 16];

        var r = t[..Limbs];
        Carry(r);
        Carry(r);
        r.CopyTo(o);
    }


    public static void Square(long[] o, long[] a) => Mul(o, a, a);


    /// <summary>o = i^(p - 2) = 1 / i.</summary>
    public static void Invert(long[] o, long[] i)
    {
        var c = Create();
        Set(c, i);
        for (var a = 253; a >= 0; a--)
        {
            Square(c, c);
            if (a != 2 && a != 4)
                Mul(c, c, i);
        }
        Set(o, c);
    }


    /// <summary>o = i^((p - 5) / 8), used for square roots when decoding Ed25519 points.</summary>
    public static void Pow2523(long[] o, long[] i)
    {
        var c = Create();
        Set(c, i);
        for (var a = 250; a >= 0; a--)
        {
            Square(c, c);
            if (a != 1)
                Mul(c, c, i);
        }
        Set(o, c);
    }
}
