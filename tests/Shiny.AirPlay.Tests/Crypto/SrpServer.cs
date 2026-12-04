using System.Numerics;
using System.Security.Cryptography;
using Shiny.AirPlay.Protocol.Crypto;

namespace Shiny.AirPlay.Tests.Crypto;


/// <summary>
/// Test-only SRP-6a server (the accessory side of HomeKit pair-setup), written from the definitions rather than
/// sharing <see cref="SrpClient"/>'s code paths: v = g^x, B = k·v + g^b, S = (A·v^u)^b.
/// </summary>
sealed class SrpServer
{
    readonly SrpGroup group;
    readonly string username;
    readonly BigInteger v;
    readonly BigInteger b;
    readonly BigInteger publicB;


    public SrpServer(SrpGroup group, string username, string password, byte[] salt, byte[]? privateKeyB = null)
    {
        this.group = group;
        this.username = username;
        this.Salt = salt;

        var x = SrpMath.PrivateKey(group, salt, username, password);
        this.v = BigInteger.ModPow(group.G, x, group.N);
        this.b = SrpMath.FromBytes(privateKeyB ?? RandomNumberGenerator.GetBytes(32));

        var k = SrpMath.Multiplier(group);
        this.publicB = (k * this.v + BigInteger.ModPow(group.G, this.b, group.N)) % group.N;
        this.PublicKey = SrpMath.ToBytes(this.publicB);
    }


    public byte[] Salt { get; }
    public byte[] PublicKey { get; }
    public byte[] Verifier => SrpMath.ToBytes(this.v);
    public byte[]? SessionKey { get; private set; }


    /// <summary>Checks the client's M1; returns M2 when it is right, null when it is not.</summary>
    public byte[]? VerifyClient(byte[] clientPublicKeyA, byte[] m1)
    {
        var a = SrpMath.FromBytes(clientPublicKeyA);
        if ((a % this.group.N).IsZero)
            throw new CryptographicException("A is 0 mod N");

        var u = SrpMath.Scrambler(this.group, a, this.publicB);
        var s = BigInteger.ModPow(a * BigInteger.ModPow(this.v, u, this.group.N), this.b, this.group.N);
        var key = SrpMath.Hash(this.group.Hash, SrpMath.ToBytes(s));

        var expected = SrpMath.ClientProof(this.group, this.username, this.Salt, a, this.publicB, key);
        if (!CryptographicOperations.FixedTimeEquals(expected, m1))
            return null;

        this.SessionKey = key;
        return SrpMath.ServerProof(this.group, a, m1, key);
    }
}
