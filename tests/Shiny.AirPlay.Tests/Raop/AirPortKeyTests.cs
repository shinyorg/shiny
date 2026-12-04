using System.Net;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Shiny.AirPlay.Protocol.Raop;
using Xunit;

namespace Shiny.AirPlay.Tests.Raop;


public class AirPortKeyTests
{
    // Known vectors: the ANNOUNCE exchange with a real AirPort Express in the "Unofficial AirPlay
    // Protocol Specification" (https://github.com/openairplay/openairplay, documentation/, section
    // 5.5 "AirPort Express Authentication"). The receiver at 10.0.1.103 (the SDP c= line) has the
    // hardware address 00:11:24:00:44:91, which is recovered from the response itself.
    const string SpecChallenge = "09KF45soMYmvj6dpsUGiIg";
    const string SpecResponse =
        "u+msU8Cc7KBrVPjI/Ir8fOL8+C5D3Jsw1+acaW3MNTndrTQAeb/a" +
        "5m10UVBX6wb/DYQGY+b28ksSwBjN0nFOk4Y2cODEf83FAh7B" +
        "mkLpmpkpplp7zVXQ+Z9DcB6gC60ZsS3t98aoR7tSzVLKZNgi2X2sC+vGsz" +
        "utQxX03HK008VjcdngHv3g1p2knoETd07T6eVfZCmPqp6Ga7Dj8VIIj/GEP3" +
        "AjjDx3lJnQBXUDmxM484YXLXZjWFXCiY8GJt6whjf7/2c3rIoT3Z7PQpEvPmM" +
        "1MXU9cv4NL59Y/q0OAVQ38foOz7eGAhfvjOsCnHU25aik7/7ToIYt1tyVtap/kA";
    const string SpecRsaAesKey =
        "5QYIqmdZGTONY5SHjEJrqAhaa0W9wzDC5i6q221mdGZJ5ubO6Kg" +
        "yhC6U83wpY87TFdPRdfPQl2kVC7+Uefmx1bXdIUo07ZcJsqMbgtje4w2JQw0b" +
        "Uw2BlzNPmVGQOxfdpGc3LXZzNE0jI1D4conUEiW6rrzikXBhk7Y/i2naw13ayy" +
        "xaSwtkiJ0ltBQGYGErbV2tx43QSNj7O0JIG9GrF2GZZ6/UHo4VH+ZXgQ4NZvP/" +
        "QXPCsLutZsvusFDzIEq7TN1fveINOiwrzlN+bckEixvhXlvoQTWE2tjbmQYhMvO" +
        "FIly5gNbZiXi0l5AdolX4jDC2vndFHqWDks/3sPikNg";

    static readonly IPAddress SpecReceiver = IPAddress.Parse("10.0.1.103");
    static readonly byte[] SpecHardwareAddress = [0x00, 0x11, 0x24, 0x00, 0x44, 0x91];


    [Fact]
    public void KeyIsThe2048BitAirPortExpressKey()
    {
        using var rsa = AirPortKey.CreatePrivate();
        Assert.Equal(2048, rsa.KeySize);
        var p = rsa.ExportParameters(true);
        Assert.Equal(65537, (int)new BigInteger(p.Exponent, isUnsigned: true, isBigEndian: true));
        Assert.Equal(256, p.Modulus!.Length);
        Assert.Equal(0xE7, p.Modulus[0]); // MIIEpQIBAAKCAQEA59dE8... -> modulus starts e7 d7 44 f2
        Assert.Equal(0xD7, p.Modulus[1]);

        using var pub = AirPortKey.CreatePublic();
        var pp = pub.ExportParameters(false);
        Assert.Equal(p.Modulus, pp.Modulus);
        Assert.Throws<CryptographicException>(() => pub.ExportParameters(true));
    }


    [Fact]
    public void AesKeyRoundTripsThroughOaep()
    {
        var aesKey = RandomNumberGenerator.GetBytes(16);
        var encrypted = AirPortKey.EncryptAesKey(aesKey);
        Assert.Equal(256, encrypted.Length);
        Assert.Equal(aesKey, AirPortKey.DecryptAesKey(encrypted));

        // OAEP is randomized
        Assert.NotEqual(encrypted, AirPortKey.EncryptAesKey(aesKey));
    }


    [Fact]
    public void DecryptsSpecRsaAesKey()
    {
        var key = AirPortKey.DecryptAesKey(Convert.FromBase64String(Pad(SpecRsaAesKey)));
        Assert.Equal(Convert.FromHexString("027d7293d8cc56a91a3b0a086d475996"), key);
    }


    [Fact]
    public void RejectsBadAesKeyLengths()
    {
        Assert.Throws<ArgumentException>(() => AirPortKey.EncryptAesKey(new byte[15]));
        Assert.Throws<CryptographicException>(() => AirPortKey.DecryptAesKey(new byte[128]));
    }


    [Fact]
    public void SignsSpecChallengeExactly()
    {
        var response = AirPortKey.SignChallenge(Encoding.ASCII.GetBytes(SpecChallenge), SpecReceiver, SpecHardwareAddress);
        Assert.Equal(SpecResponse, response);
        Assert.DoesNotContain('=', response);
    }


    [Fact]
    public void VerifiesSpecResponse()
    {
        var challenge = Encoding.ASCII.GetBytes(SpecChallenge);
        Assert.True(AirPortKey.VerifyChallengeResponse(challenge, SpecReceiver, SpecHardwareAddress, SpecResponse));
        Assert.True(AirPortKey.VerifyChallengeResponse(challenge, SpecReceiver, SpecHardwareAddress, Pad(SpecResponse)));

        // wrong address, wrong hardware address, wrong challenge, tampered response
        Assert.False(AirPortKey.VerifyChallengeResponse(challenge, IPAddress.Parse("10.0.1.101"), SpecHardwareAddress, SpecResponse));
        Assert.False(AirPortKey.VerifyChallengeResponse(challenge, SpecReceiver, [0, 0x11, 0x24, 0, 0x44, 0x92], SpecResponse));
        Assert.False(AirPortKey.VerifyChallengeResponse(Encoding.ASCII.GetBytes("19KF45soMYmvj6dpsUGiIg"), SpecReceiver, SpecHardwareAddress, SpecResponse));
        Assert.False(AirPortKey.VerifyChallengeResponse(challenge, SpecReceiver, SpecHardwareAddress, "A" + SpecResponse[1..]));
        Assert.False(AirPortKey.VerifyChallengeResponse(challenge, SpecReceiver, SpecHardwareAddress, "not base64!"));
        Assert.False(AirPortKey.VerifyChallengeResponse(challenge, SpecReceiver, SpecHardwareAddress, ""));
    }


    [Fact]
    public void AcceptsRawOrPaddedChallenge()
    {
        var raw = Convert.FromBase64String(Pad(SpecChallenge));
        Assert.Equal(16, raw.Length);
        Assert.Equal(SpecResponse, AirPortKey.SignChallenge(raw, SpecReceiver, SpecHardwareAddress));
        Assert.Equal(SpecResponse, AirPortKey.SignChallenge(Encoding.ASCII.GetBytes(Pad(SpecChallenge)), SpecReceiver, SpecHardwareAddress));
    }


    [Fact]
    public void Ipv4MappedAddressIsTreatedAsIpv4()
    {
        var mapped = SpecReceiver.MapToIPv6();
        Assert.True(mapped.IsIPv4MappedToIPv6);
        Assert.Equal(SpecResponse, AirPortKey.SignChallenge(Encoding.ASCII.GetBytes(SpecChallenge), mapped, SpecHardwareAddress));
    }


    [Fact]
    public void Ipv6RoundTrips()
    {
        var challenge = Encoding.ASCII.GetBytes(Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)).TrimEnd('='));
        var address = IPAddress.Parse("fe80::1c2b:3a4d:5e6f:7081");
        var hw = new byte[] { 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF };

        var message = AirPortKey.BuildChallengeMessage(challenge, address, hw);
        Assert.Equal(16 + 16 + 6, message.Length);

        var response = AirPortKey.SignChallenge(challenge, address, hw);
        Assert.True(AirPortKey.VerifyChallengeResponse(challenge, address, hw, response));
        Assert.False(AirPortKey.VerifyChallengeResponse(challenge, IPAddress.Parse("fe80::1"), hw, response));
    }


    [Fact]
    public void Ipv4MessageIsZeroPaddedTo32Bytes()
    {
        var challenge = Convert.FromBase64String(Pad(SpecChallenge));
        var message = AirPortKey.BuildChallengeMessage(challenge, SpecReceiver, SpecHardwareAddress);
        Assert.Equal(32, message.Length);
        Assert.Equal(challenge, message[..16]);
        Assert.Equal(new byte[] { 10, 0, 1, 103 }, message[16..20]);
        Assert.Equal(SpecHardwareAddress, message[20..26]);
        Assert.All(message[26..], b => Assert.Equal(0, b));
    }


    [Fact]
    public void SignatureMatchesPkcs1Type1RecoveredWithPublicKey()
    {
        // independent check of the raw private operation: recover m = s^e mod n with the public
        // key and compare with 00 01 FF..FF 00 || message
        var challenge = Encoding.ASCII.GetBytes(SpecChallenge);
        var response = AirPortKey.SignChallenge(challenge, SpecReceiver, SpecHardwareAddress);
        using var pub = AirPortKey.CreatePublic();
        var p = pub.ExportParameters(false);
        var s = new BigInteger(Convert.FromBase64String(Pad(response)), isUnsigned: true, isBigEndian: true);
        var m = BigInteger.ModPow(s, new BigInteger(p.Exponent, true, true), new BigInteger(p.Modulus, true, true))
            .ToByteArray(isUnsigned: true, isBigEndian: true);

        // leading 00 is dropped by BigInteger
        Assert.Equal(255, m.Length);
        Assert.Equal(0x01, m[0]);
        Assert.All(m[1..^33], b => Assert.Equal(0xFF, b));
        Assert.Equal(0x00, m[^33]);
        Assert.Equal(AirPortKey.BuildChallengeMessage(challenge, SpecReceiver, SpecHardwareAddress), m[^32..]);
    }


    [Fact]
    public void RejectsBadChallengeInputs()
    {
        Assert.Throws<ArgumentException>(() => AirPortKey.SignChallenge(new byte[8], SpecReceiver, SpecHardwareAddress));
        Assert.Throws<ArgumentException>(() => AirPortKey.SignChallenge(Encoding.ASCII.GetBytes(SpecChallenge), SpecReceiver, new byte[5]));
        Assert.Throws<ArgumentException>(() => AirPortKey.SignChallenge(Encoding.ASCII.GetBytes("!!!!notbase64!!!!!!!!!"), SpecReceiver, SpecHardwareAddress));
    }


    static string Pad(string base64) => base64 + new string('=', (4 - base64.Length % 4) % 4);
}
