using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;

namespace Shiny.AirPlay.Protocol.Crypto;


/// <summary>
/// A managed AEAD_CHACHA20_POLY1305 (RFC 8439) for the targets where
/// <see cref="System.Security.Cryptography.ChaCha20Poly1305.IsSupported"/> is false. ChaCha20 per §2.3-2.4,
/// Poly1305 per §2.5 (26-bit limbs, after poly1305-donna), and the AEAD construction per §2.8.
/// </summary>
internal static class ManagedChaCha20Poly1305
{
    public const int KeySize = 32;
    public const int NonceSize = 12;
    public const int TagSize = 16;


    public static void Encrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> aad, Span<byte> ciphertext, Span<byte> tag)
    {
        CheckArguments(key, nonce, plaintext.Length, ciphertext.Length, tag.Length);

        Span<byte> polyKey = stackalloc byte[64];
        ChaCha20Block(key, 0, nonce, polyKey);
        ChaCha20Xor(key, 1, nonce, plaintext, ciphertext);
        ComputeTag(polyKey[..32], aad, ciphertext[..plaintext.Length], tag);
        polyKey.Clear();
    }


    public static void Decrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> tag, ReadOnlySpan<byte> aad, Span<byte> plaintext)
    {
        CheckArguments(key, nonce, ciphertext.Length, plaintext.Length, tag.Length);

        Span<byte> polyKey = stackalloc byte[64];
        ChaCha20Block(key, 0, nonce, polyKey);
        Span<byte> expected = stackalloc byte[TagSize];
        ComputeTag(polyKey[..32], aad, ciphertext, expected);
        polyKey.Clear();

        if (!CryptographicOperations.FixedTimeEquals(expected, tag))
        {
            plaintext[..ciphertext.Length].Clear();
            throw new AuthenticationTagMismatchException();
        }

        ChaCha20Xor(key, 1, nonce, ciphertext, plaintext);
    }


    static void CheckArguments(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce, int inputLength, int outputLength, int tagLength)
    {
        if (key.Length != KeySize)
            throw new ArgumentException("The ChaCha20-Poly1305 key is 32 bytes", nameof(key));
        if (nonce.Length != NonceSize)
            throw new ArgumentException("The ChaCha20-Poly1305 nonce is 12 bytes", nameof(nonce));
        if (tagLength != TagSize)
            throw new ArgumentException("The ChaCha20-Poly1305 tag is 16 bytes", "tag");
        if (outputLength < inputLength)
            throw new ArgumentException("The output buffer is too small");
    }


    static void ComputeTag(ReadOnlySpan<byte> polyKey, ReadOnlySpan<byte> aad, ReadOnlySpan<byte> ciphertext, Span<byte> tag)
    {
        var mac = new Poly1305(polyKey);
        mac.Update(aad);
        mac.PadTo16(aad.Length);
        mac.Update(ciphertext);
        mac.PadTo16(ciphertext.Length);

        Span<byte> lengths = stackalloc byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(lengths, (ulong)aad.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(lengths[8..], (ulong)ciphertext.Length);
        mac.Update(lengths);
        mac.Finish(tag);
    }


    /// <summary>XORs <paramref name="input"/> with the ChaCha20 keystream starting at block <paramref name="counter"/>.</summary>
    internal static void ChaCha20Xor(ReadOnlySpan<byte> key, uint counter, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> input, Span<byte> output)
    {
        Span<byte> block = stackalloc byte[64];
        var offset = 0;
        while (offset < input.Length)
        {
            ChaCha20Block(key, counter++, nonce, block);
            var count = Math.Min(64, input.Length - offset);
            for (var i = 0; i < count; i++)
                output[offset + i] = (byte)(input[offset + i] ^ block[i]);

            offset += count;
        }
        block.Clear();
    }


    /// <summary>The ChaCha20 block function (RFC 8439 §2.3), writing 64 bytes of keystream.</summary>
    internal static void ChaCha20Block(ReadOnlySpan<byte> key, uint counter, ReadOnlySpan<byte> nonce, Span<byte> output)
    {
        Span<uint> state = stackalloc uint[16];
        state[0] = 0x61707865;
        state[1] = 0x3320646e;
        state[2] = 0x79622d32;
        state[3] = 0x6b206574;
        for (var i = 0; i < 8; i++)
            state[4 + i] = BinaryPrimitives.ReadUInt32LittleEndian(key[(i * 4)..]);

        state[12] = counter;
        for (var i = 0; i < 3; i++)
            state[13 + i] = BinaryPrimitives.ReadUInt32LittleEndian(nonce[(i * 4)..]);

        Span<uint> working = stackalloc uint[16];
        state.CopyTo(working);
        for (var i = 0; i < 10; i++)
        {
            QuarterRound(working, 0, 4, 8, 12);
            QuarterRound(working, 1, 5, 9, 13);
            QuarterRound(working, 2, 6, 10, 14);
            QuarterRound(working, 3, 7, 11, 15);
            QuarterRound(working, 0, 5, 10, 15);
            QuarterRound(working, 1, 6, 11, 12);
            QuarterRound(working, 2, 7, 8, 13);
            QuarterRound(working, 3, 4, 9, 14);
        }

        for (var i = 0; i < 16; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(output[(i * 4)..], working[i] + state[i]);

        state.Clear();
        working.Clear();
    }


    static void QuarterRound(Span<uint> s, int a, int b, int c, int d)
    {
        s[a] += s[b]; s[d] = BitOperations.RotateLeft(s[d] ^ s[a], 16);
        s[c] += s[d]; s[b] = BitOperations.RotateLeft(s[b] ^ s[c], 12);
        s[a] += s[b]; s[d] = BitOperations.RotateLeft(s[d] ^ s[a], 8);
        s[c] += s[d]; s[b] = BitOperations.RotateLeft(s[b] ^ s[c], 7);
    }
}


/// <summary>Poly1305 one-time authenticator (RFC 8439 §2.5) with 26-bit limbs, after poly1305-donna-32.</summary>
internal sealed class Poly1305
{
    const uint Mask26 = 0x3ffffff;

    readonly uint r0, r1, r2, r3, r4;
    readonly uint s1, s2, s3, s4;
    readonly uint pad0, pad1, pad2, pad3;
    uint h0, h1, h2, h3, h4;
    readonly byte[] buffer = new byte[16];
    int buffered;


    public Poly1305(ReadOnlySpan<byte> key32)
    {
        if (key32.Length != 32)
            throw new ArgumentException("A Poly1305 key is 32 bytes", nameof(key32));

        // r &= 0xffffffc0ffffffc0ffffffc0fffffff, split into 26-bit limbs
        var t0 = BinaryPrimitives.ReadUInt32LittleEndian(key32);
        var t1 = BinaryPrimitives.ReadUInt32LittleEndian(key32[4..]);
        var t2 = BinaryPrimitives.ReadUInt32LittleEndian(key32[8..]);
        var t3 = BinaryPrimitives.ReadUInt32LittleEndian(key32[12..]);
        this.r0 = t0 & 0x3ffffff;
        this.r1 = ((t0 >> 26) | (t1 << 6)) & 0x3ffff03;
        this.r2 = ((t1 >> 20) | (t2 << 12)) & 0x3ffc0ff;
        this.r3 = ((t2 >> 14) | (t3 << 18)) & 0x3f03fff;
        this.r4 = (t3 >> 8) & 0x00fffff;

        this.s1 = this.r1 * 5;
        this.s2 = this.r2 * 5;
        this.s3 = this.r3 * 5;
        this.s4 = this.r4 * 5;

        this.pad0 = BinaryPrimitives.ReadUInt32LittleEndian(key32[16..]);
        this.pad1 = BinaryPrimitives.ReadUInt32LittleEndian(key32[20..]);
        this.pad2 = BinaryPrimitives.ReadUInt32LittleEndian(key32[24..]);
        this.pad3 = BinaryPrimitives.ReadUInt32LittleEndian(key32[28..]);
    }


    public void Update(ReadOnlySpan<byte> data)
    {
        if (this.buffered > 0)
        {
            var take = Math.Min(16 - this.buffered, data.Length);
            data[..take].CopyTo(this.buffer.AsSpan(this.buffered));
            this.buffered += take;
            data = data[take..];
            if (this.buffered == 16)
            {
                this.Block(this.buffer, 1u << 24);
                this.buffered = 0;
            }
        }

        while (data.Length >= 16)
        {
            this.Block(data, 1u << 24);
            data = data[16..];
        }

        if (data.Length > 0)
        {
            data.CopyTo(this.buffer);
            this.buffered = data.Length;
        }
    }


    /// <summary>Feeds the zero padding that brings a field of <paramref name="length"/> bytes to a 16-byte boundary.</summary>
    public void PadTo16(int length)
    {
        var rem = length % 16;
        if (rem != 0)
        {
            Span<byte> zeros = stackalloc byte[16];
            zeros.Clear();
            this.Update(zeros[..(16 - rem)]);
        }
    }


    public void Finish(Span<byte> tag16)
    {
        if (this.buffered > 0)
        {
            // final partial block: append 0x01 then zeros, and no 2^128 bit
            Span<byte> last = stackalloc byte[16];
            last.Clear();
            this.buffer.AsSpan(0, this.buffered).CopyTo(last);
            last[this.buffered] = 1;
            this.Block(last, 0);
            this.buffered = 0;
        }

        uint h0 = this.h0, h1 = this.h1, h2 = this.h2, h3 = this.h3, h4 = this.h4;

        // fully carry h
        uint c = h1 >> 26; h1 &= Mask26;
        h2 += c; c = h2 >> 26; h2 &= Mask26;
        h3 += c; c = h3 >> 26; h3 &= Mask26;
        h4 += c; c = h4 >> 26; h4 &= Mask26;
        h0 += c * 5; c = h0 >> 26; h0 &= Mask26;
        h1 += c;

        // g = h + 5 - 2^130; use g when it did not go negative
        var g0 = h0 + 5; c = g0 >> 26; g0 &= Mask26;
        var g1 = h1 + c; c = g1 >> 26; g1 &= Mask26;
        var g2 = h2 + c; c = g2 >> 26; g2 &= Mask26;
        var g3 = h3 + c; c = g3 >> 26; g3 &= Mask26;
        var g4 = h4 + c - (1u << 26);

        var mask = (g4 >> 31) - 1; // all ones when g4 >= 0
        g0 &= mask; g1 &= mask; g2 &= mask; g3 &= mask; g4 &= mask;
        mask = ~mask;
        h0 = (h0 & mask) | g0;
        h1 = (h1 & mask) | g1;
        h2 = (h2 & mask) | g2;
        h3 = (h3 & mask) | g3;
        h4 = (h4 & mask) | g4;

        // h mod 2^128, then + pad
        h0 = h0 | (h1 << 26);
        h1 = (h1 >> 6) | (h2 << 20);
        h2 = (h2 >> 12) | (h3 << 14);
        h3 = (h3 >> 18) | (h4 << 8);

        ulong f = (ulong)h0 + this.pad0; h0 = (uint)f;
        f = (ulong)h1 + this.pad1 + (f >> 32); h1 = (uint)f;
        f = (ulong)h2 + this.pad2 + (f >> 32); h2 = (uint)f;
        f = (ulong)h3 + this.pad3 + (f >> 32); h3 = (uint)f;

        BinaryPrimitives.WriteUInt32LittleEndian(tag16, h0);
        BinaryPrimitives.WriteUInt32LittleEndian(tag16[4..], h1);
        BinaryPrimitives.WriteUInt32LittleEndian(tag16[8..], h2);
        BinaryPrimitives.WriteUInt32LittleEndian(tag16[12..], h3);

        this.h0 = this.h1 = this.h2 = this.h3 = this.h4 = 0;
    }


    void Block(ReadOnlySpan<byte> m, uint hibit)
    {
        var t0 = BinaryPrimitives.ReadUInt32LittleEndian(m);
        var t1 = BinaryPrimitives.ReadUInt32LittleEndian(m[4..]);
        var t2 = BinaryPrimitives.ReadUInt32LittleEndian(m[8..]);
        var t3 = BinaryPrimitives.ReadUInt32LittleEndian(m[12..]);

        this.h0 += t0 & Mask26;
        this.h1 += ((t0 >> 26) | (t1 << 6)) & Mask26;
        this.h2 += ((t1 >> 20) | (t2 << 12)) & Mask26;
        this.h3 += ((t2 >> 14) | (t3 << 18)) & Mask26;
        this.h4 += (t3 >> 8) | hibit;

        ulong d0 = (ulong)this.h0 * this.r0 + (ulong)this.h1 * this.s4 + (ulong)this.h2 * this.s3 + (ulong)this.h3 * this.s2 + (ulong)this.h4 * this.s1;
        ulong d1 = (ulong)this.h0 * this.r1 + (ulong)this.h1 * this.r0 + (ulong)this.h2 * this.s4 + (ulong)this.h3 * this.s3 + (ulong)this.h4 * this.s2;
        ulong d2 = (ulong)this.h0 * this.r2 + (ulong)this.h1 * this.r1 + (ulong)this.h2 * this.r0 + (ulong)this.h3 * this.s4 + (ulong)this.h4 * this.s3;
        ulong d3 = (ulong)this.h0 * this.r3 + (ulong)this.h1 * this.r2 + (ulong)this.h2 * this.r1 + (ulong)this.h3 * this.r0 + (ulong)this.h4 * this.s4;
        ulong d4 = (ulong)this.h0 * this.r4 + (ulong)this.h1 * this.r3 + (ulong)this.h2 * this.r2 + (ulong)this.h3 * this.r1 + (ulong)this.h4 * this.r0;

        ulong c = d0 >> 26; this.h0 = (uint)d0 & Mask26;
        d1 += c; c = d1 >> 26; this.h1 = (uint)d1 & Mask26;
        d2 += c; c = d2 >> 26; this.h2 = (uint)d2 & Mask26;
        d3 += c; c = d3 >> 26; this.h3 = (uint)d3 & Mask26;
        d4 += c; c = d4 >> 26; this.h4 = (uint)d4 & Mask26;
        this.h0 += (uint)c * 5;
        c = this.h0 >> 26; this.h0 &= Mask26;
        this.h1 += (uint)c;
    }
}
