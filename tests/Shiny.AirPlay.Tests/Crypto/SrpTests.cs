using System.Security.Cryptography;
using Shiny.AirPlay.Protocol.Crypto;
using Xunit;

namespace Shiny.AirPlay.Tests.Crypto;


public class SrpTests
{
    // RFC 5054 Appendix B (1024-bit group, g = 2, SHA-1)
    const string Salt = "BEB25379D1A8581EB5A727673A2441EE";
    const string K = "7556AA045AEF2CDD07ABAF0F665C3E818913186F";
    const string X = "94B7555AABE9127CC58CCF4993DB6CF84D16C124";
    const string V =
        "7E273DE8696FFC4F4E337D05B4B375BEB0DDE1569E8FA00A9886D8129BADA1F1822223CA1A605B530E379BA4729FDC59" +
        "F105B4787E5186F5C671085A1447B52A48CF1970B4FB6F8400BBF4CEBFBB168152E08AB5EA53D15C1AFF87B2B9DA6E04" +
        "E058AD51CC72BFC9033B564E26480D78E955A5E29E7AB245DB2BE315E2099AFB";
    const string PrivateA = "60975527035CF2AD1989806F0407210BC81EDC04E2762A56AFD529DDDA2D4393";
    const string PrivateB = "E487CB59D31AC550471E81F00F6928E01DDA08E974A004F49E61F5D105284D20";
    const string A =
        "61D5E490F6F1B79547B0704C436F523DD0E560F0C64115BB72557EC44352E8903211C04692272D8B2D1A5358A2CF1B6E" +
        "0BFCF99F921530EC8E39356179EAE45E42BA92AEACED825171E1E8B9AF6D9C03E1327F44BE087EF06530E69F66615261" +
        "EEF54073CA11CF5858F0EDFDFE15EFEAB349EF5D76988A3672FAC47B0769447B";
    const string B =
        "BD0C61512C692C0CB6D041FA01BB152D4916A1E77AF46AE105393011BAF38964DC46A0670DD125B95A981652236F99D9" +
        "B681CBF87837EC996C6DA04453728610D0C6DDB58B318885D7D82C7F8DEB75CE7BD4FBAA37089E6F9C6059F388838E7A" +
        "00030B331EB76840910440B1B27AAEAEEB4012B7D7665238A8E3FB004B117B58";
    const string U = "CE38B9593487DA98554ED47D70A7AE5F462EF019";
    const string Premaster =
        "B0DC82BABCF30674AE450C0287745E7990A3381F63B387AAF271A10D233861E359B48220F7C4693C9AE12B0A6F67809F" +
        "0876E2D013800D6C41BB59B6D5979B5C00A172B4A2A5903A0BDCAF8A709585EB2AFAFA8F3499B200210DCC1F10EB3394" +
        "3CD67FC88A2F39A4BE5BEC4EC0A3212DC346D7E474B29EDE8A469FFECA686E5A";


    static byte[] Hex(string hex) => Convert.FromHexString(hex);


    [Fact]
    public void Multiplier_MatchesRfc5054()
    {
        var k = SrpMath.Multiplier(SrpGroup.Rfc5054Group1024Sha1);
        Assert.Equal(K, Convert.ToHexString(SrpMath.ToBytes(k)));
    }


    [Fact]
    public void PrivateKey_MatchesRfc5054()
    {
        var x = SrpMath.PrivateKey(SrpGroup.Rfc5054Group1024Sha1, Hex(Salt), "alice", "password123");
        Assert.Equal(X, Convert.ToHexString(SrpMath.ToBytes(x)));
    }


    [Fact]
    public void Client_MatchesRfc5054()
    {
        var client = new SrpClient(SrpGroup.Rfc5054Group1024Sha1, "alice", "password123", Hex(PrivateA));
        Assert.Equal(A, Convert.ToHexString(client.PublicKey));

        client.ProcessChallenge(Hex(Salt), Hex(B));
        Assert.Equal(U, Convert.ToHexString(SrpMath.ToBytes(client.Scrambler)));
        Assert.Equal(Premaster, Convert.ToHexString(client.PremasterSecret!));
        Assert.Equal(SHA1.HashData(Hex(Premaster)), client.SessionKey);
        Assert.Equal(20, client.Proof.Length);
    }


    [Fact]
    public void TestServer_MatchesRfc5054()
    {
        var server = new SrpServer(SrpGroup.Rfc5054Group1024Sha1, "alice", "password123", Hex(Salt), Hex(PrivateB));
        Assert.Equal(V, Convert.ToHexString(server.Verifier));
        Assert.Equal(B, Convert.ToHexString(server.PublicKey));

        var client = new SrpClient(SrpGroup.Rfc5054Group1024Sha1, "alice", "password123", Hex(PrivateA));
        client.ProcessChallenge(server.Salt, server.PublicKey);
        var m2 = server.VerifyClient(client.PublicKey, client.Proof);
        Assert.NotNull(m2);
        Assert.True(client.VerifyServerProof(m2));
        Assert.Equal(server.SessionKey, client.SessionKey);
    }


    [Fact]
    public void HomeKit_ClientAndServer_AgreeAndVerify()
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var server = new SrpServer(SrpGroup.HomeKit, "Pair-Setup", "3939", salt);
        var client = new SrpClient("Pair-Setup", "3939");

        client.ProcessChallenge(server.Salt, server.PublicKey);
        Assert.Equal(64, client.Proof.Length);
        Assert.Equal(64, client.SessionKey.Length);

        var m2 = server.VerifyClient(client.PublicKey, client.Proof);
        Assert.NotNull(m2);
        Assert.True(client.VerifyServerProof(m2));
        Assert.Equal(server.SessionKey, client.SessionKey);
    }


    [Fact]
    public void HomeKit_Deterministic_WithFixedKeys()
    {
        var salt = Hex("0102030405060708090A0B0C0D0E0F10");
        var a = RandomNumberGenerator.GetBytes(32);
        var c1 = new SrpClient("Pair-Setup", "3939", a);
        var c2 = new SrpClient("Pair-Setup", "3939", a);
        Assert.Equal(c1.PublicKey, c2.PublicKey);

        var server = new SrpServer(SrpGroup.HomeKit, "Pair-Setup", "3939", salt);
        c1.ProcessChallenge(salt, server.PublicKey);
        c2.ProcessChallenge(salt, server.PublicKey);
        Assert.Equal(c1.Proof, c2.Proof);
        Assert.Equal(c1.SessionKey, c2.SessionKey);
    }


    [Fact]
    public void HomeKit_WrongPin_FailsBothWays()
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var server = new SrpServer(SrpGroup.HomeKit, "Pair-Setup", "3939", salt);
        var client = new SrpClient("Pair-Setup", "1234");

        client.ProcessChallenge(server.Salt, server.PublicKey);
        Assert.Null(server.VerifyClient(client.PublicKey, client.Proof));
        Assert.False(client.VerifyServerProof(new byte[64]));
    }


    [Fact]
    public void ProcessChallenge_RejectsZeroModN()
    {
        var client = new SrpClient("Pair-Setup", "3939");
        var salt = new byte[16];
        Assert.Throws<CryptographicException>(() => client.ProcessChallenge(salt, new byte[384]));
        Assert.Throws<CryptographicException>(() => client.ProcessChallenge(salt, SrpGroup.HomeKit.PrimeBytes));
    }


    [Fact]
    public void Proof_BeforeChallenge_Throws()
    {
        var client = new SrpClient("Pair-Setup", "3939");
        Assert.Throws<InvalidOperationException>(() => client.Proof);
        Assert.Throws<InvalidOperationException>(() => client.SessionKey);
    }
}
