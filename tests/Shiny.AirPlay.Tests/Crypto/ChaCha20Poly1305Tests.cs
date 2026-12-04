using System.Security.Cryptography;
using System.Text;
using Shiny.AirPlay.Protocol.Crypto;
using Xunit;

namespace Shiny.AirPlay.Tests.Crypto;


public class ChaCha20Poly1305Tests
{
    // RFC 8439 §2.8.2
    static readonly byte[] Key = Convert.FromHexString("808182838485868788898a8b8c8d8e8f909192939495969798999a9b9c9d9e9f");
    static readonly byte[] Nonce = Convert.FromHexString("070000004041424344454647");
    static readonly byte[] Aad = Convert.FromHexString("50515253c0c1c2c3c4c5c6c7");
    static readonly byte[] Plaintext = Encoding.ASCII.GetBytes(
        "Ladies and Gentlemen of the class of '99: If I could offer you only one tip for the future, sunscreen would be it."
    );
    static readonly byte[] Ciphertext = Convert.FromHexString(
        "d31a8d34648e60db7b86afbc53ef7ec2a4aded51296e08fea9e2b5a736ee62d63dbea45e8ca9671282fafb69da92728b" +
        "1a71de0a9e060b2905d6a5b67ecd3b3692ddbd7f2d778b8c9803aee328091b58fab324e4fad675945585808b4831d7bc" +
        "3ff4def08e4b7a9de576d26586cec64b6116"
    );
    static readonly byte[] Tag = Convert.FromHexString("1ae10b594f09e26a7e902ecbd0600691");


    public static TheoryData<bool> Implementations => [false, true];


    [Fact]
    public void Poly1305_MatchesRfc8439()
    {
        // RFC 8439 §2.5.2
        var key = Convert.FromHexString("85d6be7857556d337f4452fe42d506a80103808afb0db2fd4abff6af4149f51b");
        var mac = new Poly1305(key);
        mac.Update("Cryptographic Forum Research Group"u8);
        var tag = new byte[16];
        mac.Finish(tag);
        Assert.Equal("a8061dc1305136c6c22b8baf0c0127a9", Convert.ToHexStringLower(tag));
    }


    [Fact]
    public void ChaCha20Block_MatchesRfc8439()
    {
        // RFC 8439 §2.3.2
        var key = Convert.FromHexString("000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f");
        var nonce = Convert.FromHexString("000000090000004a00000000");
        var block = new byte[64];
        ManagedChaCha20Poly1305.ChaCha20Block(key, 1, nonce, block);
        Assert.Equal(
            "10f1e7e4d13b5915500fdd1fa32071c4c7d1f4c733c068030422aa9ac3d46c4e" +
            "d2826446079faa0914c2d705d98b02a2b5129cd1de164eb9cbd083e8a2503c4e",
            Convert.ToHexStringLower(block)
        );
    }


    [Theory]
    [MemberData(nameof(Implementations))]
    public void Encrypt_MatchesRfc8439(bool managed)
    {
        ChaCha20Poly1305Cipher.ForceManaged = managed;
        try
        {
            var result = ChaCha20Poly1305Cipher.Encrypt(Key, Nonce, Plaintext, Aad);
            Assert.Equal(Ciphertext, result.AsSpan(0, Plaintext.Length).ToArray());
            Assert.Equal(Tag, result.AsSpan(Plaintext.Length).ToArray());

            var ciphertext = new byte[Plaintext.Length];
            var tag = new byte[16];
            ChaCha20Poly1305Cipher.Encrypt(Key, Nonce, Plaintext, Aad, ciphertext, tag);
            Assert.Equal(Ciphertext, ciphertext);
            Assert.Equal(Tag, tag);
        }
        finally
        {
            ChaCha20Poly1305Cipher.ForceManaged = false;
        }
    }


    [Theory]
    [MemberData(nameof(Implementations))]
    public void Decrypt_MatchesRfc8439(bool managed)
    {
        ChaCha20Poly1305Cipher.ForceManaged = managed;
        try
        {
            var plaintext = ChaCha20Poly1305Cipher.Decrypt(Key, Nonce, [.. Ciphertext, .. Tag], Aad);
            Assert.Equal(Plaintext, plaintext);

            var buffer = new byte[Ciphertext.Length];
            ChaCha20Poly1305Cipher.Decrypt(Key, Nonce, Ciphertext, Tag, Aad, buffer);
            Assert.Equal(Plaintext, buffer);
        }
        finally
        {
            ChaCha20Poly1305Cipher.ForceManaged = false;
        }
    }


    [Theory]
    [MemberData(nameof(Implementations))]
    public void Decrypt_RejectsTampering(bool managed)
    {
        ChaCha20Poly1305Cipher.ForceManaged = managed;
        try
        {
            byte[] sealedBox = [.. Ciphertext, .. Tag];

            var badCiphertext = (byte[])sealedBox.Clone();
            badCiphertext[10] ^= 1;
            Assert.ThrowsAny<CryptographicException>(() => ChaCha20Poly1305Cipher.Decrypt(Key, Nonce, badCiphertext, Aad));

            var badTag = (byte[])sealedBox.Clone();
            badTag[^1] ^= 1;
            Assert.ThrowsAny<CryptographicException>(() => ChaCha20Poly1305Cipher.Decrypt(Key, Nonce, badTag, Aad));

            Assert.ThrowsAny<CryptographicException>(() => ChaCha20Poly1305Cipher.Decrypt(Key, Nonce, sealedBox, []));
            Assert.ThrowsAny<CryptographicException>(() => ChaCha20Poly1305Cipher.Decrypt(Key, Nonce, Tag.AsSpan(0, 8), Aad));
        }
        finally
        {
            ChaCha20Poly1305Cipher.ForceManaged = false;
        }
    }


    [Fact]
    public void Managed_MatchesPlatform_ForManySizes()
    {
        if (!ChaCha20Poly1305.IsSupported)
            return;

        var key = RandomNumberGenerator.GetBytes(32);
        var nonce = ChaCha20Poly1305Cipher.Nonce(42UL);
        foreach (var size in new[] { 0, 1, 15, 16, 17, 63, 64, 65, 255, 1024, 4099 })
        {
            var plaintext = RandomNumberGenerator.GetBytes(size);
            var aad = RandomNumberGenerator.GetBytes(size % 23);

            var native = ChaCha20Poly1305Cipher.Encrypt(key, nonce, plaintext, aad);
            ChaCha20Poly1305Cipher.ForceManaged = true;
            try
            {
                var managed = ChaCha20Poly1305Cipher.Encrypt(key, nonce, plaintext, aad);
                Assert.Equal(native, managed);
                Assert.Equal(plaintext, ChaCha20Poly1305Cipher.Decrypt(key, nonce, managed, aad));
            }
            finally
            {
                ChaCha20Poly1305Cipher.ForceManaged = false;
            }
        }
    }


    [Fact]
    public void Nonce_FromCounter_IsFourZerosThenLittleEndian()
    {
        Assert.Equal("000000000100000000000000", Convert.ToHexStringLower(ChaCha20Poly1305Cipher.Nonce(1UL)));
        Assert.Equal("000000000807060504030201", Convert.ToHexStringLower(ChaCha20Poly1305Cipher.Nonce(0x0102030405060708UL)));
    }


    [Fact]
    public void Nonce_FromLabel_IsFourZerosThenAscii()
    {
        var nonce = ChaCha20Poly1305Cipher.Nonce("PV-Msg02");
        Assert.Equal(12, nonce.Length);
        Assert.Equal(new byte[4], nonce.AsSpan(0, 4).ToArray());
        Assert.Equal("PV-Msg02"u8.ToArray(), nonce.AsSpan(4).ToArray());
        Assert.Throws<ArgumentException>(() => ChaCha20Poly1305Cipher.Nonce("PS-Msg5"));
    }
}
