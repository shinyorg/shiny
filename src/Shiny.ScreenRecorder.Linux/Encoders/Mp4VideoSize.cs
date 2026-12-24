using System.Buffers.Binary;

namespace Shiny.ScreenRecorder.Encoders;


/// <summary>
/// Reads the video track's size back out of a finished MP4 (<c>moov/trak/tkhd</c>).
/// </summary>
/// <remarks>
/// When the capture size isn't known up front (x11grab, or a portal stream with no size hint) the encoder keeps
/// the source's own size, so the file is the only place the real dimensions can come from.
/// </remarks>
internal static class Mp4VideoSize
{
    public static (int Width, int Height)? TryRead(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return FindTrackSize(stream, 0, stream.Length, depth: 0);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }


    internal static (int Width, int Height)? TryRead(Stream stream)
        => FindTrackSize(stream, 0, stream.Length, depth: 0);


    // walks moov -> trak -> tkhd, returning the first track with a non-zero size (audio tracks are 0x0)
    static (int Width, int Height)? FindTrackSize(Stream stream, long start, long end, int depth)
    {
        Span<byte> header = stackalloc byte[16];
        var position = start;

        while (position + 8 <= end && depth < 4)
        {
            stream.Position = position;
            if (stream.Read(header[..8]) < 8)
                return null;

            long size = BinaryPrimitives.ReadUInt32BigEndian(header);
            var type = System.Text.Encoding.ASCII.GetString(header.Slice(4, 4));
            var headerLength = 8L;

            if (size == 1)
            {
                if (stream.Read(header.Slice(8, 8)) < 8)
                    return null;

                size = (long)BinaryPrimitives.ReadUInt64BigEndian(header.Slice(8, 8));
                headerLength = 16;
            }
            else if (size == 0)
            {
                size = end - position;
            }

            if (size < headerLength || position + size > end)
                return null;

            var found = type switch
            {
                "moov" or "trak" => FindTrackSize(stream, position + headerLength, position + size, depth + 1),
                "tkhd" => ReadTrackHeader(stream, position + headerLength, size - headerLength),
                _ => null
            };

            if (found != null)
                return found;

            position += size;
        }

        return null;
    }


    static (int Width, int Height)? ReadTrackHeader(Stream stream, long start, long length)
    {
        // version 0: 84-byte body, version 1: 96; width and height are the last two 16.16 fixed-point fields
        Span<byte> body = stackalloc byte[96];
        if (length < 84 || length > body.Length)
            return null;

        stream.Position = start;
        var read = stream.Read(body[..(int)length]);
        if (read < length)
            return null;

        var version = body[0];
        var expected = version == 1 ? 96 : 84;
        if (length < expected)
            return null;

        var width = (int)(BinaryPrimitives.ReadUInt32BigEndian(body.Slice(expected - 8, 4)) >> 16);
        var height = (int)(BinaryPrimitives.ReadUInt32BigEndian(body.Slice(expected - 4, 4)) >> 16);

        return width > 0 && height > 0 ? (width, height) : null;
    }
}
