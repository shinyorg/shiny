using System.Numerics;
using System.Security.Cryptography;

namespace Shiny.AirPlay.Protocol.Crypto;


/// <summary>
/// The client side of SRP-6a as HomeKit / AirPlay 2 pair-setup uses it (the same conventions as csrp, HAP-python and
/// pyatv): RFC 5054 3072-bit group, g = 5, SHA-512, and
/// <list type="bullet">
/// <item>k = H(N | PAD(g)), u = H(PAD(A) | PAD(B)), x = H(salt | H(username ":" password))</item>
/// <item>S = (B - k·g^x)^(a + u·x) mod N, K = H(S) with S minimally encoded</item>
/// <item>M1 = H(H(N) xor H(g) | H(username) | salt | A | B | K), M2 = H(A | M1 | K)</item>
/// </list>
/// A, B, S and g are minimally encoded (no leading zeros) everywhere except inside k and u, which pad to the width of N.
/// That matches csrp's <c>BN_bn2bin</c> and srptools' <c>int_to_bytes</c>, which is what Apple devices accept.
/// </summary>
internal sealed class SrpClient
{
    readonly SrpGroup group;
    readonly string username;
    readonly string password;
    readonly BigInteger a;
    readonly BigInteger publicA;
    byte[]? proof;
    byte[]? sessionKey;


    public SrpClient(string username, string password, byte[]? privateKeyA = null)
        : this(SrpGroup.HomeKit, username, password, privateKeyA) { }


    /// <summary>Runs over any group/hash - used to check the core against the RFC 5054 Appendix B vector.</summary>
    internal SrpClient(SrpGroup group, string username, string password, byte[]? privateKeyA = null)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(username);
        ArgumentNullException.ThrowIfNull(password);

        this.group = group;
        this.username = username;
        this.password = password;

        var aBytes = privateKeyA ?? RandomNumberGenerator.GetBytes(32);
        this.a = SrpMath.FromBytes(aBytes);
        if (this.a.IsZero)
            throw new ArgumentException("The SRP private key cannot be zero", nameof(privateKeyA));

        this.publicA = BigInteger.ModPow(group.G, this.a, group.N);
        this.PublicKey = SrpMath.ToBytes(this.publicA);
    }


    /// <summary>A = g^a mod N, minimal big-endian bytes.</summary>
    public byte[] PublicKey { get; }

    /// <summary>M1 (the hash length - 64 bytes for SHA-512). Available after <see cref="ProcessChallenge"/>.</summary>
    public byte[] Proof => this.proof ?? throw new InvalidOperationException("Call ProcessChallenge first");

    /// <summary>K = H(S) (64 bytes for SHA-512). Available after <see cref="ProcessChallenge"/>.</summary>
    public byte[] SessionKey => this.sessionKey ?? throw new InvalidOperationException("Call ProcessChallenge first");

    /// <summary>The premaster secret S, minimal big-endian bytes (exposed for test vectors).</summary>
    internal byte[]? PremasterSecret { get; private set; }

    /// <summary>u (exposed for test vectors).</summary>
    internal BigInteger Scrambler { get; private set; }


    public void ProcessChallenge(ReadOnlySpan<byte> salt, ReadOnlySpan<byte> serverPublicKeyB)
    {
        var n = this.group.N;
        var b = SrpMath.FromBytes(serverPublicKeyB);
        if (SrpMath.Mod(b, n).IsZero)
            throw new CryptographicException("The SRP server public key B is 0 mod N");

        var u = SrpMath.Scrambler(this.group, this.publicA, b);
        if (u.IsZero)
            throw new CryptographicException("The SRP scrambling parameter u is 0");

        var k = SrpMath.Multiplier(this.group);
        var x = SrpMath.PrivateKey(this.group, salt, this.username, this.password);
        var gx = BigInteger.ModPow(this.group.G, x, n);
        var baseValue = SrpMath.Mod(b - k * gx, n);
        var s = BigInteger.ModPow(baseValue, this.a + u * x, n);

        this.Scrambler = u;
        this.PremasterSecret = SrpMath.ToBytes(s);
        this.sessionKey = SrpMath.Hash(this.group.Hash, this.PremasterSecret);
        this.proof = SrpMath.ClientProof(this.group, this.username, salt, this.publicA, b, this.sessionKey);
    }


    /// <summary>Checks the server's M2 = H(A | M1 | K) in constant time.</summary>
    public bool VerifyServerProof(ReadOnlySpan<byte> m2)
    {
        var expected = SrpMath.ServerProof(this.group, this.publicA, this.Proof, this.SessionKey);
        return CryptographicOperations.FixedTimeEquals(expected, m2);
    }
}
