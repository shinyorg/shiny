using System.Buffers.Binary;

namespace Shiny.AirPlay.Tests.Audio;


/// <summary>
/// Minimal Core Audio Format (CAF) reader/writer for the ALAC tests: 'desc', 'kuki', 'pakt' (BER
/// varint packet sizes) and 'data'. Not a general CAF implementation.
/// </summary>
sealed class CafFile
{
    public double SampleRate { get; init; }
    public string FormatId { get; init; } = "";
    public int FramesPerPacket { get; init; }
    public int ChannelsPerFrame { get; init; }
    public byte[] Cookie { get; init; } = [];
    public long ValidFrames { get; init; }
    public int PrimingFrames { get; init; }
    public int RemainderFrames { get; init; }
    public List<byte[]> Packets { get; init; } = [];


    public static CafFile Load(string path) => Parse(File.ReadAllBytes(path));


    public static CafFile Parse(ReadOnlySpan<byte> file)
    {
        if (!file[..4].SequenceEqual("caff"u8))
            throw new InvalidDataException("Not a CAF file");

        var pos = 8;
        double sampleRate = 0;
        var formatId = "";
        var framesPerPacket = 0;
        var channels = 0;
        byte[] cookie = [];
        var sizes = new List<long>();
        long validFrames = 0;
        var priming = 0;
        var remainder = 0;
        var data = ReadOnlySpan<byte>.Empty;

        while (pos + 12 <= file.Length)
        {
            var type = System.Text.Encoding.ASCII.GetString(file.Slice(pos, 4));
            var size = BinaryPrimitives.ReadInt64BigEndian(file.Slice(pos + 4, 8));
            pos += 12;
            if (size < 0)
                size = file.Length - pos; // 'data' of unknown size runs to the end

            var body = file.Slice(pos, (int)size);
            switch (type)
            {
                case "desc":
                    sampleRate = BinaryPrimitives.ReadDoubleBigEndian(body);
                    formatId = System.Text.Encoding.ASCII.GetString(body.Slice(8, 4));
                    framesPerPacket = (int)BinaryPrimitives.ReadUInt32BigEndian(body[20..]);
                    channels = (int)BinaryPrimitives.ReadUInt32BigEndian(body[24..]);
                    break;

                case "kuki":
                    cookie = body.ToArray();
                    break;

                case "pakt":
                    var packetCount = BinaryPrimitives.ReadInt64BigEndian(body);
                    validFrames = BinaryPrimitives.ReadInt64BigEndian(body[8..]);
                    priming = BinaryPrimitives.ReadInt32BigEndian(body[16..]);
                    remainder = BinaryPrimitives.ReadInt32BigEndian(body[20..]);
                    var p = 24;
                    for (var i = 0; i < packetCount; i++)
                        sizes.Add(ReadBer(body, ref p));
                    break;

                case "data":
                    data = body[4..]; // skip the edit count
                    break;
            }
            pos += (int)size;
        }

        var packets = new List<byte[]>(sizes.Count);
        var offset = 0;
        foreach (var s in sizes)
        {
            packets.Add(data.Slice(offset, (int)s).ToArray());
            offset += (int)s;
        }

        return new CafFile
        {
            SampleRate = sampleRate,
            FormatId = formatId,
            FramesPerPacket = framesPerPacket,
            ChannelsPerFrame = channels,
            Cookie = cookie,
            ValidFrames = validFrames,
            PrimingFrames = priming,
            RemainderFrames = remainder,
            Packets = packets
        };
    }


    /// <summary>Writes an ALAC CAF holding <paramref name="packets"/>, all <paramref name="framesPerPacket"/> long except possibly the last.</summary>
    public static byte[] WriteAlac(byte[] cookie, int sampleRate, int channels, int framesPerPacket, long validFrames, IReadOnlyList<byte[]> packets)
    {
        using var ms = new MemoryStream();
        ms.Write("caff"u8);
        WriteU16(ms, 1);
        WriteU16(ms, 0);

        // desc
        Chunk(ms, "desc", 32);
        var desc = new byte[32];
        BinaryPrimitives.WriteDoubleBigEndian(desc, sampleRate);
        "alac"u8.CopyTo(desc.AsSpan(8));
        BinaryPrimitives.WriteUInt32BigEndian(desc.AsSpan(12), 1); // format flags: 16-bit source
        BinaryPrimitives.WriteUInt32BigEndian(desc.AsSpan(16), 0); // bytes per packet: variable
        BinaryPrimitives.WriteUInt32BigEndian(desc.AsSpan(20), (uint)framesPerPacket);
        BinaryPrimitives.WriteUInt32BigEndian(desc.AsSpan(24), (uint)channels);
        BinaryPrimitives.WriteUInt32BigEndian(desc.AsSpan(28), 0); // bits per channel: compressed
        ms.Write(desc);

        // kuki
        Chunk(ms, "kuki", cookie.Length);
        ms.Write(cookie);

        // pakt
        var table = new MemoryStream();
        foreach (var packet in packets)
            WriteBer(table, packet.Length);

        Chunk(ms, "pakt", 24 + table.Length);
        var header = new byte[24];
        BinaryPrimitives.WriteInt64BigEndian(header, packets.Count);
        BinaryPrimitives.WriteInt64BigEndian(header.AsSpan(8), validFrames);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(16), 0);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(20), (int)((long)packets.Count * framesPerPacket - validFrames));
        ms.Write(header);
        table.Position = 0;
        table.CopyTo(ms);

        // data
        var dataLength = 4L + packets.Sum(x => (long)x.Length);
        Chunk(ms, "data", dataLength);
        WriteU16(ms, 0);
        WriteU16(ms, 0); // edit count
        foreach (var packet in packets)
            ms.Write(packet);

        return ms.ToArray();
    }


    static long ReadBer(ReadOnlySpan<byte> buffer, ref int pos)
    {
        long value = 0;
        byte b;
        do
        {
            b = buffer[pos++];
            value = (value << 7) | (uint)(b & 0x7f);
        }
        while ((b & 0x80) != 0);
        return value;
    }


    static void WriteBer(Stream stream, long value)
    {
        Span<byte> tmp = stackalloc byte[10];
        var n = 0;
        do
        {
            tmp[n++] = (byte)(value & 0x7f);
            value >>= 7;
        }
        while (value != 0);

        for (var i = n - 1; i >= 0; i--)
            stream.WriteByte((byte)(tmp[i] | (i > 0 ? 0x80 : 0)));
    }


    static void Chunk(Stream stream, string type, long size)
    {
        stream.Write(System.Text.Encoding.ASCII.GetBytes(type));
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(b, size);
        stream.Write(b);
    }


    static void WriteU16(Stream stream, ushort value)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(b, value);
        stream.Write(b);
    }
}
