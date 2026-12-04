using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Shiny.AirPlay.Protocol.Crypto;


/// <summary>
/// AEAD_CHACHA20_POLY1305 (RFC 8439): 32-byte key, 12-byte nonce, 16-byte tag. Uses the platform's
/// <see cref="ChaCha20Poly1305"/> when it is supported and <see cref="ManagedChaCha20Poly1305"/> otherwise.
/// A failed tag check throws <see cref="CryptographicException"/> (<see cref="AuthenticationTagMismatchException"/>).
/// </summary>
internal static class ChaCha20Poly1305Cipher
{
    public const int KeySize = 32;
    public const int NonceSize = 12;
    public const int TagSize = 16;

    [ThreadStatic]
    static bool forceManaged;

    /// <summary>
    /// Tests flip this to exercise the managed implementation on a platform that has a native one. Per thread, so a test
    /// that sets it cannot change what code on other threads runs.
    /// </summary>
    internal static bool ForceManaged
    {
        get => forceManaged;
        set => forceManaged = value;
    }

    static bool UseNative => !ForceManaged && ChaCha20Poly1305.IsSupported;


    public static byte[] Encrypt(ReadOnlySpan<byte> key32, ReadOnlySpan<byte> nonce12, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> aad)
    {
        var result = new byte[plaintext.Length + TagSize];
        Encrypt(key32, nonce12, plaintext, aad, result.AsSpan(0, plaintext.Length), result.AsSpan(plaintext.Length));
        return result;
    }


    public static byte[] Decrypt(ReadOnlySpan<byte> key32, ReadOnlySpan<byte> nonce12, ReadOnlySpan<byte> ciphertextAndTag, ReadOnlySpan<byte> aad)
    {
        if (ciphertextAndTag.Length < TagSize)
            throw new CryptographicException("The ciphertext is shorter than the authentication tag");

        var length = ciphertextAndTag.Length - TagSize;
        var result = new byte[length];
        Decrypt(key32, nonce12, ciphertextAndTag[..length], ciphertextAndTag[length..], aad, result);
        return result;
    }


    public static void Encrypt(ReadOnlySpan<byte> key32, ReadOnlySpan<byte> nonce12, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> aad, Span<byte> ciphertext, Span<byte> tag16)
    {
        if (UseNative)
        {
            using var cipher = new ChaCha20Poly1305(key32);
            cipher.Encrypt(nonce12, plaintext, ciphertext[..plaintext.Length], tag16[..TagSize], aad);
        }
        else
        {
            ManagedChaCha20Poly1305.Encrypt(key32, nonce12, plaintext, aad, ciphertext, tag16[..TagSize]);
        }
    }


    public static void Decrypt(ReadOnlySpan<byte> key32, ReadOnlySpan<byte> nonce12, ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> tag16, ReadOnlySpan<byte> aad, Span<byte> plaintext)
    {
        if (tag16.Length != TagSize)
            throw new CryptographicException("The authentication tag is 16 bytes");

        if (UseNative)
        {
            using var cipher = new ChaCha20Poly1305(key32);
            cipher.Decrypt(nonce12, ciphertext, tag16, plaintext[..ciphertext.Length], aad);
        }
        else
        {
            ManagedChaCha20Poly1305.Decrypt(key32, nonce12, ciphertext, tag16, aad, plaintext);
        }
    }


    /// <summary>HAP channel nonce: 4 zero bytes followed by the 64-bit little-endian frame counter.</summary>
    public static byte[] Nonce(ulong counter)
    {
        var nonce = new byte[NonceSize];
        BinaryPrimitives.WriteUInt64LittleEndian(nonce.AsSpan(4), counter);
        return nonce;
    }


    /// <summary>HAP pairing nonce: 4 zero bytes followed by an 8-character ASCII label such as "PV-Msg02".</summary>
    public static byte[] Nonce(string label)
    {
        ArgumentNullException.ThrowIfNull(label);
        if (label.Length != 8 || !Ascii.IsValid(label))
            throw new ArgumentException("A pairing nonce label is 8 ASCII characters", nameof(label));

        var nonce = new byte[NonceSize];
        Encoding.ASCII.GetBytes(label, nonce.AsSpan(4));
        return nonce;
    }
}
