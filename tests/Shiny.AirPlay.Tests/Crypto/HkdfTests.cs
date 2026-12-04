using System.Security.Cryptography;
using System.Text;
using Shiny.AirPlay.Protocol.Crypto;
using Xunit;

namespace Shiny.AirPlay.Tests.Crypto;


public class HkdfTests
{
    [Theory]
    [InlineData("Pair-Setup-Encrypt-Salt", "Pair-Setup-Encrypt-Info", 32)]
    [InlineData("Control-Salt", "Control-Read-Encryption-Key", 32)]
    [InlineData("", "", 64)]
    [InlineData("salt", "info", 100)]
    public void Sha512_MatchesRfc5869ExtractThenExpand(string salt, string info, int length)
    {
        var ikm = Convert.FromHexString("0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b");
        var expected = ManualHkdf(ikm, Encoding.UTF8.GetBytes(salt), Encoding.UTF8.GetBytes(info), length);

        var actual = Hkdf.Sha512(ikm, salt, info, length);
        Assert.Equal(expected, actual);
    }


    [Fact]
    public void Sha512_DefaultsTo32Bytes()
    {
        Assert.Equal(32, Hkdf.Sha512(new byte[32], "a", "b").Length);
    }


    // RFC 5869 §2.2 / §2.3 written out with HMAC so the wrapper is checked against the definition
    static byte[] ManualHkdf(byte[] ikm, byte[] salt, byte[] info, int length)
    {
        var prk = HMACSHA512.HashData(salt.Length == 0 ? new byte[64] : salt, ikm);
        var okm = new List<byte>();
        var previous = Array.Empty<byte>();
        for (byte counter = 1; okm.Count < length; counter++)
        {
            byte[] block = [.. previous, .. info, counter];
            previous = HMACSHA512.HashData(prk, block);
            okm.AddRange(previous);
        }
        return okm.Take(length).ToArray();
    }
}
