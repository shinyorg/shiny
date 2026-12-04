using System.Security.Cryptography;
using System.Text;

namespace Shiny.AirPlay.Protocol.Crypto;


/// <summary>HKDF-SHA-512 (RFC 5869) with the UTF-8 salt / info strings HomeKit and AirPlay 2 use.</summary>
internal static class Hkdf
{
    public static byte[] Sha512(ReadOnlySpan<byte> ikm, string salt, string info, int length = 32)
    {
        ArgumentNullException.ThrowIfNull(salt);
        ArgumentNullException.ThrowIfNull(info);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(length);

        var output = new byte[length];
        HKDF.DeriveKey(HashAlgorithmName.SHA512, ikm, output, Encoding.UTF8.GetBytes(salt), Encoding.UTF8.GetBytes(info));
        return output;
    }
}
