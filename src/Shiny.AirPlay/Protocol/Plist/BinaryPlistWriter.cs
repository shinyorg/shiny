using System.Buffers.Binary;
using System.Collections;
using System.Text;

namespace Shiny.AirPlay.Protocol.Plist;


/// <summary>Writes <c>bplist00</c>. See <see cref="BinaryPlist"/> for the supported types.</summary>
internal sealed class BinaryPlistWriter
{
    const int MaxDepth = 512;

    readonly List<object> objects = [];


    public static byte[] Write(object value)
    {
        var writer = new BinaryPlistWriter();
        writer.Flatten(value, 0);
        return writer.Serialize();
    }


    sealed record ArrayNode(int[] Refs);
    sealed record DictionaryNode(int[] Keys, int[] Values);


    /// <summary>Assigns object ids depth-first (containers before their children) and returns the value's id.</summary>
    int Flatten(object? value, int depth)
    {
        if (depth > MaxDepth)
            throw new NotSupportedException("The plist nests too deeply (or contains a reference cycle)");

        var id = this.objects.Count;
        switch (value)
        {
            case null:
                throw new NotSupportedException("Binary plists cannot hold null values");

            case string:
            case byte[]:
            case ReadOnlyMemory<byte>:
            case bool:
            case sbyte or byte or short or ushort or int or uint or long or ulong:
            case float or double:
            case DateTime or DateTimeOffset:
                this.objects.Add(value);
                return id;

            case IDictionary dictionary:
            {
                this.objects.Add(null!); // reserve the id; filled in below
                var keys = new List<int>(dictionary.Count);
                var values = new List<int>(dictionary.Count);
                var entries = new List<(string Key, object? Value)>(dictionary.Count);
                foreach (DictionaryEntry entry in dictionary)
                {
                    var key = entry.Key as string ?? throw new NotSupportedException("Binary plist dictionary keys must be strings");
                    entries.Add((key, entry.Value));
                }

                foreach (var (key, _) in entries)
                    keys.Add(this.Flatten(key, depth + 1));

                foreach (var (_, item) in entries)
                    values.Add(this.Flatten(item, depth + 1));

                this.objects[id] = new DictionaryNode([.. keys], [.. values]);
                return id;
            }

            case IList list:
            {
                this.objects.Add(null!);
                var refs = new int[list.Count];
                for (var i = 0; i < refs.Length; i++)
                    refs[i] = this.Flatten(list[i], depth + 1);

                this.objects[id] = new ArrayNode(refs);
                return id;
            }

            default:
                throw new NotSupportedException($"Binary plists cannot hold a {value.GetType().FullName}");
        }
    }


    byte[] Serialize()
    {
        var count = this.objects.Count;
        var refSize = SizeFor((ulong)(count - 1));

        using var stream = new MemoryStream();
        stream.Write(BinaryPlist.Magic);

        var offsets = new long[count];
        for (var i = 0; i < count; i++)
        {
            offsets[i] = stream.Position;
            this.WriteObject(stream, this.objects[i], refSize);
        }

        var offsetTableOffset = stream.Position;
        var offsetSize = SizeFor((ulong)offsetTableOffset);
        foreach (var offset in offsets)
            WriteSized(stream, (ulong)offset, offsetSize);

        // trailer: 5 unused bytes, sort version, offset int size, object ref size, then three 64-bit big-endian values
        Span<byte> trailer = stackalloc byte[32];
        trailer.Clear();
        trailer[6] = (byte)offsetSize;
        trailer[7] = (byte)refSize;
        BinaryPrimitives.WriteUInt64BigEndian(trailer[8..], (ulong)count);
        BinaryPrimitives.WriteUInt64BigEndian(trailer[16..], 0); // top object
        BinaryPrimitives.WriteUInt64BigEndian(trailer[24..], (ulong)offsetTableOffset);
        stream.Write(trailer);

        return stream.ToArray();
    }


    void WriteObject(Stream stream, object value, int refSize)
    {
        switch (value)
        {
            case bool b:
                stream.WriteByte(b ? (byte)0x09 : (byte)0x08);
                break;

            case sbyte v: WriteInteger(stream, v); break;
            case byte v: WriteInteger(stream, v); break;
            case short v: WriteInteger(stream, v); break;
            case ushort v: WriteInteger(stream, v); break;
            case int v: WriteInteger(stream, v); break;
            case uint v: WriteInteger(stream, v); break;
            case long v: WriteInteger(stream, v); break;
            case ulong v:
                if (v > long.MaxValue)
                {
                    // a 128-bit integer whose high 64 bits are zero, as CoreFoundation writes unsigned values
                    stream.WriteByte(0x14);
                    WriteSized(stream, 0, 8);
                    WriteSized(stream, v, 8);
                }
                else
                {
                    WriteInteger(stream, (long)v);
                }
                break;

            case float f:
            {
                Span<byte> buffer = stackalloc byte[5];
                buffer[0] = 0x22;
                BinaryPrimitives.WriteSingleBigEndian(buffer[1..], f);
                stream.Write(buffer);
                break;
            }

            case double d:
            {
                Span<byte> buffer = stackalloc byte[9];
                buffer[0] = 0x23;
                BinaryPrimitives.WriteDoubleBigEndian(buffer[1..], d);
                stream.Write(buffer);
                break;
            }

            case DateTime date:
                WriteDate(stream, date.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(date, DateTimeKind.Utc) : date.ToUniversalTime());
                break;

            case DateTimeOffset date:
                WriteDate(stream, date.UtcDateTime);
                break;

            case byte[] data:
                WriteMarker(stream, 0x4, data.Length);
                stream.Write(data);
                break;

            case ReadOnlyMemory<byte> memory:
                WriteMarker(stream, 0x4, memory.Length);
                stream.Write(memory.Span);
                break;

            case string s:
                if (Ascii.IsValid(s))
                {
                    WriteMarker(stream, 0x5, s.Length);
                    stream.Write(Encoding.ASCII.GetBytes(s));
                }
                else
                {
                    WriteMarker(stream, 0x6, s.Length);
                    stream.Write(Encoding.BigEndianUnicode.GetBytes(s));
                }
                break;

            case ArrayNode array:
                WriteMarker(stream, 0xA, array.Refs.Length);
                foreach (var r in array.Refs)
                    WriteSized(stream, (ulong)r, refSize);
                break;

            case DictionaryNode dictionary:
                WriteMarker(stream, 0xD, dictionary.Keys.Length);
                foreach (var r in dictionary.Keys)
                    WriteSized(stream, (ulong)r, refSize);
                foreach (var r in dictionary.Values)
                    WriteSized(stream, (ulong)r, refSize);
                break;

            default:
                throw new NotSupportedException($"Binary plists cannot hold a {value.GetType().FullName}");
        }
    }


    static void WriteDate(Stream stream, DateTime utc)
    {
        Span<byte> buffer = stackalloc byte[9];
        buffer[0] = 0x33;
        BinaryPrimitives.WriteDoubleBigEndian(buffer[1..], (utc - BinaryPlist.Epoch).TotalSeconds);
        stream.Write(buffer);
    }


    /// <summary>Integers: unsigned 1, 2 or 4 bytes when they fit, otherwise (and always when negative) 8 bytes signed.</summary>
    static void WriteInteger(Stream stream, long value)
    {
        var size = value < 0 ? 8 : SizeFor((ulong)value);
        var power = BitLength(size);
        stream.WriteByte((byte)(0x10 | power));
        WriteSized(stream, unchecked((ulong)value), size);
    }


    /// <summary>A type nibble plus a count: counts of 15 or more spill into a following integer object.</summary>
    static void WriteMarker(Stream stream, int type, int count)
    {
        if (count < 15)
        {
            stream.WriteByte((byte)((type << 4) | count));
        }
        else
        {
            stream.WriteByte((byte)((type << 4) | 0xF));
            WriteInteger(stream, count);
        }
    }


    static void WriteSized(Stream stream, ulong value, int size)
    {
        Span<byte> buffer = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(buffer, value);
        stream.Write(buffer[(8 - size)..]);
    }


    static int SizeFor(ulong value) => value switch
    {
        <= byte.MaxValue => 1,
        <= ushort.MaxValue => 2,
        <= uint.MaxValue => 4,
        _ => 8
    };


    static int BitLength(int size) => size switch
    {
        1 => 0,
        2 => 1,
        4 => 2,
        _ => 3
    };
}
