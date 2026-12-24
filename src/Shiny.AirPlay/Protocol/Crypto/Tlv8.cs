namespace Shiny.AirPlay.Protocol.Crypto;


/// <summary>
/// HomeKit TLV8: a type byte, a length byte (0-255) and the value. Values over 255 bytes are written as consecutive
/// items of the same type, which <see cref="Decode"/> merges back together.
/// </summary>
internal static class Tlv8
{
    const int MaxFragment = 255;


    public static byte[] Encode(params (byte Type, byte[] Value)[] items)
    {
        ArgumentNullException.ThrowIfNull(items);

        var size = 0;
        foreach (var (_, value) in items)
        {
            ArgumentNullException.ThrowIfNull(value);
            var fragments = Math.Max(1, (value.Length + MaxFragment - 1) / MaxFragment);
            size += fragments * 2 + value.Length;
        }

        var result = new byte[size];
        var offset = 0;
        foreach (var (type, value) in items)
        {
            var position = 0;
            do
            {
                var length = Math.Min(MaxFragment, value.Length - position);
                result[offset++] = type;
                result[offset++] = (byte)length;
                value.AsSpan(position, length).CopyTo(result.AsSpan(offset));
                offset += length;
                position += length;
            }
            while (position < value.Length);
        }

        return result;
    }


    /// <summary>
    /// Decodes TLV8 items. Consecutive items of the same type are one fragmented value and are concatenated; a later,
    /// non-adjacent item of a type already seen replaces the earlier value (HomeKit uses a zero-length separator item to
    /// split lists, which callers that need lists should parse themselves).
    /// </summary>
    public static Dictionary<byte, byte[]> Decode(ReadOnlySpan<byte> data)
    {
        var result = new Dictionary<byte, byte[]>();
        var offset = 0;

        while (offset < data.Length)
        {
            // measure the whole run of consecutive items of this type first, so a value split into many fragments
            // is allocated and copied once rather than once per fragment
            var type = data[offset];
            var end = offset;
            var total = 0;
            do
            {
                if (end + 2 > data.Length)
                    throw new FormatException("TLV8 item is missing its length byte");

                var length = data[end + 1];
                end += 2;
                if (end + length > data.Length)
                    throw new FormatException($"TLV8 item 0x{type:X2} claims {length} bytes but only {data.Length - end} remain");

                end += length;
                total += length;
            }
            while (end < data.Length && data[end] == type);

            var value = new byte[total];
            var position = 0;
            while (offset < end)
            {
                var length = data[offset + 1];
                data.Slice(offset + 2, length).CopyTo(value.AsSpan(position));
                position += length;
                offset += 2 + length;
            }
            result[type] = value;
        }

        return result;
    }
}


/// <summary>HomeKit pairing TLV8 types (HAP specification, table 5-6).</summary>
internal static class TlvType
{
    public const byte Method = 0;
    public const byte Identifier = 1;
    public const byte Salt = 2;
    public const byte PublicKey = 3;
    public const byte Proof = 4;
    public const byte EncryptedData = 5;
    public const byte State = 6;
    public const byte Error = 7;
    public const byte RetryDelay = 8;
    public const byte Certificate = 9;
    public const byte Signature = 10;
    public const byte Permissions = 11;
    public const byte FragmentData = 12;
    public const byte FragmentLast = 13;
    public const byte Flags = 19;
    public const byte Separator = 255;
}
