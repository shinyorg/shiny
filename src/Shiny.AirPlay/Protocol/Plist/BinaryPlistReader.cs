using System.Buffers.Binary;
using System.Text;

namespace Shiny.AirPlay.Protocol.Plist;


/// <summary>Reads <c>bplist00</c>. See <see cref="BinaryPlist"/> for the returned types. Malformed input throws <see cref="FormatException"/>.</summary>
internal ref struct BinaryPlistReader
{
    const int TrailerSize = 32;
    const int MaxDepth = 512;

    readonly ReadOnlySpan<byte> data;
    readonly int offsetSize;
    readonly int refSize;
    readonly int objectCount;
    readonly int offsetTableOffset;

    // Objects can be shared, so a few hundred bytes of arrays that each reference the next one twice expand
    // exponentially. Every object read, container slot and data byte copied out is charged against a budget
    // proportional to the input: a plist whose containers are not shared (what CoreFoundation writes) uses a few
    // units per input byte. Strings are immutable, so a shared one is decoded (and charged) once and reused.
    readonly string?[] strings;
    long budget;


    BinaryPlistReader(ReadOnlySpan<byte> data)
    {
        if (data.Length < BinaryPlist.Magic.Length + TrailerSize || !data.StartsWith("bplist0"u8))
            throw new FormatException("Not a binary plist (missing the bplist00 header)");

        var trailer = data[^TrailerSize..];
        this.data = data;
        this.offsetSize = trailer[6];
        this.refSize = trailer[7];
        var objects = BinaryPrimitives.ReadUInt64BigEndian(trailer[8..]);
        var top = BinaryPrimitives.ReadUInt64BigEndian(trailer[16..]);
        var table = BinaryPrimitives.ReadUInt64BigEndian(trailer[24..]);

        if (this.offsetSize is < 1 or > 8 || this.refSize is < 1 or > 8)
            throw new FormatException("Binary plist trailer has invalid integer sizes");
        if (objects == 0 || objects > int.MaxValue || top >= objects)
            throw new FormatException("Binary plist trailer has an invalid object count or top object");
        if (table < (ulong)BinaryPlist.Magic.Length || table + objects * (ulong)this.offsetSize > (ulong)(data.Length - TrailerSize))
            throw new FormatException("Binary plist offset table is out of range");

        this.objectCount = (int)objects;
        this.offsetTableOffset = (int)table;
        this.TopObject = (int)top;
        this.budget = BudgetFor(data.Length);
        this.strings = new string?[this.objectCount];
    }


    /// <summary>The work allowed for a plist of <paramref name="length"/> bytes.</summary>
    internal static long BudgetFor(int length) => 8L * length + 4096;


    int TopObject { get; }


    public static object Read(ReadOnlySpan<byte> data)
    {
        var reader = new BinaryPlistReader(data);
        return reader.ReadObject(reader.TopObject, 0);
    }


    object ReadObject(int index, int depth)
    {
        if (depth > MaxDepth)
            throw new FormatException("Binary plist nests too deeply (or contains a reference cycle)");

        this.Charge(1);

        var offset = this.ObjectOffset(index);
        var marker = this.data[offset];
        var type = marker >> 4;
        var info = marker & 0xF;
        var position = offset + 1;

        switch (type)
        {
            case 0x0:
                return info switch
                {
                    0x8 => false,
                    0x9 => true,
                    _ => throw new FormatException($"Unsupported binary plist singleton 0x{marker:X2}")
                };

            case 0x1:
                return this.ReadIntegerValue(position, info);

            case 0x2:
                return info switch
                {
                    2 => (double)BinaryPrimitives.ReadSingleBigEndian(this.Slice(position, 4)),
                    3 => BinaryPrimitives.ReadDoubleBigEndian(this.Slice(position, 8)),
                    _ => throw new FormatException($"Unsupported binary plist real size {1 << info}")
                };

            case 0x3:
                if (info != 3)
                    throw new FormatException("Binary plist dates are 8-byte reals");
                return BinaryPlist.Epoch.AddSeconds(BinaryPrimitives.ReadDoubleBigEndian(this.Slice(position, 8)));

            case 0x4:
            {
                var length = this.ReadCount(ref position, info);
                this.Charge(length);
                return this.Slice(position, length).ToArray();
            }

            case 0x5:
            case 0x6:
                return this.ReadString(index, type, position, info);

            case 0x8:
            {
                // UID (NSKeyedArchiver): 1-16 bytes big-endian, returned as a long
                var size = info + 1;
                var bytes = this.Slice(position, size);
                long value = 0;
                foreach (var b in bytes)
                    value = (value << 8) | b;
                return value;
            }

            case 0xA:
            case 0xC: // set - read like an array
            {
                var count = this.ReadCount(ref position, info);
                var refs = this.Slice(position, checked(count * this.refSize));
                this.Charge(count);
                var list = new List<object>(count);
                for (var i = 0; i < count; i++)
                    list.Add(this.ReadObject(this.ReadRef(refs, i), depth + 1));
                return list;
            }

            case 0xD:
            {
                var count = this.ReadCount(ref position, info);
                var refs = this.Slice(position, checked(count * 2 * this.refSize));
                this.Charge(count);
                var dictionary = new Dictionary<string, object>(count);
                for (var i = 0; i < count; i++)
                {
                    var key = this.ReadObject(this.ReadRef(refs, i), depth + 1) as string
                        ?? throw new FormatException("Binary plist dictionary keys must be strings");

                    dictionary[key] = this.ReadObject(this.ReadRef(refs, count + i), depth + 1);
                }
                return dictionary;
            }

            default:
                throw new FormatException($"Unsupported binary plist object marker 0x{marker:X2}");
        }
    }


    string ReadString(int index, int type, int position, int info)
    {
        var cached = this.strings[index];
        if (cached == null)
        {
            var length = this.ReadCount(ref position, info);
            this.Charge(length);
            cached = type == 0x5
                ? Encoding.ASCII.GetString(this.Slice(position, length))
                : Encoding.BigEndianUnicode.GetString(this.Slice(position, checked(length * 2)));
            this.strings[index] = cached;
        }
        return cached;
    }


    void Charge(int units)
    {
        this.budget -= units;
        if (this.budget < 0)
            throw new FormatException("Binary plist expands too far (shared objects referenced too many times)");
    }


    /// <summary>
    /// Integers of 2^info bytes: 1, 2 and 4 bytes are unsigned, 8 bytes signed, and 16 bytes (CoreFoundation's way of
    /// writing values above <see cref="long.MaxValue"/>) are read from their low 64 bits.
    /// </summary>
    object ReadIntegerValue(int position, int info)
    {
        switch (info)
        {
            case 0: return (long)this.Slice(position, 1)[0];
            case 1: return (long)BinaryPrimitives.ReadUInt16BigEndian(this.Slice(position, 2));
            case 2: return (long)BinaryPrimitives.ReadUInt32BigEndian(this.Slice(position, 4));
            case 3: return BinaryPrimitives.ReadInt64BigEndian(this.Slice(position, 8));
            case 4:
            {
                var bytes = this.Slice(position, 16);
                var high = BinaryPrimitives.ReadInt64BigEndian(bytes);
                var low = BinaryPrimitives.ReadUInt64BigEndian(bytes[8..]);
                if (high == 0 && low > long.MaxValue)
                    return low;
                if ((high == 0 && low <= long.MaxValue) || (high == -1 && low > long.MaxValue))
                    return unchecked((long)low);
                throw new FormatException("Binary plist integer does not fit in 64 bits");
            }
            default:
                throw new FormatException($"Unsupported binary plist integer size {1 << info}");
        }
    }


    /// <summary>The count in a marker's low nibble, or in the integer object that follows when the nibble is 0xF.</summary>
    int ReadCount(ref int position, int info)
    {
        if (info != 0xF)
            return info;

        var marker = this.Slice(position, 1)[0];
        if (marker >> 4 != 0x1)
            throw new FormatException("Binary plist length is not followed by an integer");

        var power = marker & 0xF;
        if (power > 3)
            throw new FormatException("Binary plist length is too large");

        var value = this.ReadIntegerValue(position + 1, power);
        position += 1 + (1 << power);

        var count = (long)value;
        if (count < 0 || count > this.data.Length)
            throw new FormatException("Binary plist length is out of range");

        return (int)count;
    }


    int ObjectOffset(int index)
    {
        if ((uint)index >= (uint)this.objectCount)
            throw new FormatException($"Binary plist object reference {index} is out of range");

        var value = ReadSized(this.data.Slice(this.offsetTableOffset + index * this.offsetSize, this.offsetSize));
        if (value < (ulong)BinaryPlist.Magic.Length || value >= (ulong)this.offsetTableOffset)
            throw new FormatException($"Binary plist object {index} has an out-of-range offset");

        return (int)value;
    }


    readonly int ReadRef(ReadOnlySpan<byte> refs, int i)
    {
        var value = ReadSized(refs.Slice(i * this.refSize, this.refSize));
        if (value >= (ulong)this.objectCount)
            throw new FormatException($"Binary plist object reference {value} is out of range");

        return (int)value;
    }


    readonly ReadOnlySpan<byte> Slice(int position, int length)
    {
        if (length < 0 || position < 0 || position > this.data.Length - TrailerSize - length)
            throw new FormatException("Binary plist object runs past the end of the data");

        return this.data.Slice(position, length);
    }


    static ulong ReadSized(ReadOnlySpan<byte> bytes)
    {
        ulong value = 0;
        foreach (var b in bytes)
            value = (value << 8) | b;
        return value;
    }
}
