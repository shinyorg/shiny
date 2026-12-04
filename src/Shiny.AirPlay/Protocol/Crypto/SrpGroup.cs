using System.Numerics;
using System.Security.Cryptography;

namespace Shiny.AirPlay.Protocol.Crypto;


/// <summary>An SRP group (safe prime N and generator g) plus the hash the protocol runs over.</summary>
internal sealed class SrpGroup
{
    public SrpGroup(string primeHex, int generator, HashAlgorithmName hash)
    {
        this.PrimeBytes = Convert.FromHexString(primeHex);
        this.N = SrpMath.FromBytes(this.PrimeBytes);
        this.G = new BigInteger(generator);
        this.Hash = hash;
    }


    public BigInteger N { get; }
    public BigInteger G { get; }
    public HashAlgorithmName Hash { get; }

    /// <summary>N as big-endian bytes; its length is the padding width PAD() uses.</summary>
    public byte[] PrimeBytes { get; }
    public int Length => this.PrimeBytes.Length;


    /// <summary>RFC 5054 Appendix A 1024-bit group, g = 2, SHA-1 - only used for the RFC 5054 Appendix B test vector.</summary>
    public static SrpGroup Rfc5054Group1024Sha1 { get; } = new(
        "EEAF0AB9ADB38DD69C33F80AFA8FC5E86072618775FF3C0B9EA2314C" +
        "9C256576D674DF7496EA81D3383B4813D692C6E0E0D5D8E250B98BE4" +
        "8E495C1D6089DAD15DC7D7B46154D6B6CE8EF4AD69B15D4982559B29" +
        "7BCF1885C529F566660E57EC68EDBC3C05726CC02FD4CBF4976EAA9A" +
        "FD5138FE8376435B9FC61D2FC0EB06E3",
        2,
        HashAlgorithmName.SHA1
    );


    /// <summary>The HomeKit group: RFC 5054 Appendix A 3072-bit group, g = 5, SHA-512.</summary>
    public static SrpGroup HomeKit { get; } = new(
        "FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD129024E08" +
        "8A67CC74020BBEA63B139B22514A08798E3404DDEF9519B3CD3A431B" +
        "302B0A6DF25F14374FE1356D6D51C245E485B576625E7EC6F44C42E9" +
        "A637ED6B0BFF5CB6F406B7EDEE386BFB5A899FA5AE9F24117C4B1FE6" +
        "49286651ECE45B3DC2007CB8A163BF0598DA48361C55D39A69163FA8" +
        "FD24CF5F83655D23DCA3AD961C62F356208552BB9ED529077096966D" +
        "670C354E4ABC9804F1746C08CA18217C32905E462E36CE3BE39E772C" +
        "180E86039B2783A2EC07A28FB5C55DF06F4C52C9DE2BCBF695581718" +
        "3995497CEA956AE515D2261898FA051015728E5A8AAAC42DAD33170D" +
        "04507A33A85521ABDF1CBA64ECFB850458DBEF0A8AEA71575D060C7D" +
        "B3970F85A6E1E4C7ABF5AE8CDB0933D71E8C94E04A25619DCEE3D226" +
        "1AD2EE6BF12FFA06D98A0864D87602733EC86A64521F2B18177B200C" +
        "BBE117577A615D6C770988C0BAD946E208E24FA074E5AB3143DB5BFC" +
        "E0FD108E4B82D120A93AD2CAFFFFFFFFFFFFFFFF",
        5,
        HashAlgorithmName.SHA512
    );
}


/// <summary>Byte encodings and hashing shared by the SRP client (and the test-only server).</summary>
internal static class SrpMath
{
    /// <summary>Unsigned big-endian bytes to a non-negative integer.</summary>
    public static BigInteger FromBytes(ReadOnlySpan<byte> bigEndian) => new(bigEndian, isUnsigned: true, isBigEndian: true);


    /// <summary>The minimal unsigned big-endian encoding (OpenSSL <c>BN_bn2bin</c>); zero is a single 0x00 byte.</summary>
    public static byte[] ToBytes(BigInteger value)
    {
        if (value.Sign < 0)
            throw new ArgumentOutOfRangeException(nameof(value), "SRP values are non-negative");

        return value.ToByteArray(isUnsigned: true, isBigEndian: true);
    }


    /// <summary>PAD(): the unsigned big-endian encoding left-padded with zeros to <paramref name="length"/> bytes.</summary>
    public static byte[] Pad(BigInteger value, int length)
    {
        var raw = ToBytes(value);
        if (raw.Length > length)
            throw new ArgumentOutOfRangeException(nameof(value), "The value is wider than the group");

        var result = new byte[length];
        raw.CopyTo(result, length - raw.Length);
        return result;
    }


    public static byte[] Hash(HashAlgorithmName algorithm, params byte[][] parts)
    {
        using var hash = IncrementalHash.CreateHash(algorithm);
        foreach (var part in parts)
            hash.AppendData(part);

        return hash.GetHashAndReset();
    }


    /// <summary>k = H(N | PAD(g)).</summary>
    public static BigInteger Multiplier(SrpGroup group)
        => FromBytes(Hash(group.Hash, group.PrimeBytes, Pad(group.G, group.Length)));


    /// <summary>u = H(PAD(A) | PAD(B)).</summary>
    public static BigInteger Scrambler(SrpGroup group, BigInteger a, BigInteger b)
        => FromBytes(Hash(group.Hash, Pad(a, group.Length), Pad(b, group.Length)));


    /// <summary>x = H(salt | H(username ":" password)).</summary>
    public static BigInteger PrivateKey(SrpGroup group, ReadOnlySpan<byte> salt, string username, string password)
    {
        var inner = Hash(group.Hash, System.Text.Encoding.UTF8.GetBytes(username + ":" + password));
        return FromBytes(Hash(group.Hash, salt.ToArray(), inner));
    }


    /// <summary>M1 = H(H(N) xor H(g) | H(username) | salt | A | B | K), with A and B minimally encoded.</summary>
    public static byte[] ClientProof(SrpGroup group, string username, ReadOnlySpan<byte> salt, BigInteger a, BigInteger b, byte[] sessionKey)
    {
        var hn = Hash(group.Hash, group.PrimeBytes);
        var hg = Hash(group.Hash, ToBytes(group.G));
        for (var i = 0; i < hn.Length; i++)
            hn[i] ^= hg[i];

        var hu = Hash(group.Hash, System.Text.Encoding.UTF8.GetBytes(username));
        return Hash(group.Hash, hn, hu, salt.ToArray(), ToBytes(a), ToBytes(b), sessionKey);
    }


    /// <summary>M2 = H(A | M1 | K), with A minimally encoded.</summary>
    public static byte[] ServerProof(SrpGroup group, BigInteger a, byte[] clientProof, byte[] sessionKey)
        => Hash(group.Hash, ToBytes(a), clientProof, sessionKey);


    /// <summary>Non-negative <paramref name="value"/> mod <paramref name="modulus"/>.</summary>
    public static BigInteger Mod(BigInteger value, BigInteger modulus)
    {
        var r = BigInteger.Remainder(value, modulus);
        return r.Sign < 0 ? r + modulus : r;
    }
}
