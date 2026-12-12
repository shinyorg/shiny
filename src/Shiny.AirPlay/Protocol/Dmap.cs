using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace Shiny.AirPlay.Protocol;


/// <summary>
/// DMAP / DAAP tagged metadata (the <c>application/x-dmap-tagged</c> body of a metadata SET_PARAMETER) and the
/// text/parameters bodies for volume and progress.
/// </summary>
internal static class Dmap
{
    public static byte[] EncodeTrack(AirPlayMetadata metadata)
    {
        var items = new List<byte[]>();
        if (metadata.Title != null)
            items.Add(Item("minm", Encoding.UTF8.GetBytes(metadata.Title)));
        if (metadata.Artist != null)
            items.Add(Item("asar", Encoding.UTF8.GetBytes(metadata.Artist)));
        if (metadata.Album != null)
            items.Add(Item("asal", Encoding.UTF8.GetBytes(metadata.Album)));

        var content = items.SelectMany(x => x).ToArray();
        return Item("mlit", content);
    }


    public static byte[] Item(string tag, ReadOnlySpan<byte> value)
    {
        var result = new byte[8 + value.Length];
        Encoding.ASCII.GetBytes(tag, result.AsSpan(0, 4));
        BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(4), value.Length);
        value.CopyTo(result.AsSpan(8));
        return result;
    }


    /// <summary>
    /// How many "mlit" containers deep <see cref="Decode"/> descends. Senders nest one level; the cap stops a
    /// crafted body (any LAN host can send one to the receiver) from recursing until the stack overflows.
    /// </summary>
    internal const int MaxDepth = 8;


    /// <summary>Parses a DMAP container into tag -> value (nested "mlit" is flattened, up to <see cref="MaxDepth"/>).</summary>
    public static Dictionary<string, byte[]> Decode(ReadOnlySpan<byte> data)
    {
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        DecodeInto(data, result, 0);
        return result;
    }


    static void DecodeInto(ReadOnlySpan<byte> data, Dictionary<string, byte[]> result, int depth)
    {
        var offset = 0;
        while (offset + 8 <= data.Length)
        {
            var tag = Encoding.ASCII.GetString(data.Slice(offset, 4));
            var length = BinaryPrimitives.ReadInt32BigEndian(data.Slice(offset + 4));
            if (length < 0 || offset + 8 + length > data.Length)
                return;

            var value = data.Slice(offset + 8, length);
            if (tag == "mlit")
            {
                // containers past the cap are skipped, not parsed
                if (depth < MaxDepth)
                    DecodeInto(value, result, depth + 1);
            }
            else
                result[tag] = value.ToArray();

            offset += 8 + length;
        }
    }


    public static AirPlayMetadata? ToMetadata(Dictionary<string, byte[]> tags, AirPlayMetadata? existing)
    {
        string? Text(string tag) => tags.TryGetValue(tag, out var v) ? Encoding.UTF8.GetString(v) : null;
        var title = Text("minm");
        var artist = Text("asar");
        var album = Text("asal");
        if (title == null && artist == null && album == null)
            return existing;

        return (existing ?? new AirPlayMetadata()) with { Title = title, Artist = artist, Album = album };
    }


    /// <summary>0..1 to the AirPlay dB scale: -30 (quietest) .. 0, -144 = mute.</summary>
    public static double ToDecibels(double volume)
    {
        if (volume <= 0.0001)
            return -144.0;

        return -30.0 + 30.0 * Math.Clamp(volume, 0, 1);
    }


    public static double FromDecibels(double db)
    {
        if (db <= -30.0)
            return 0;

        return Math.Clamp((db + 30.0) / 30.0, 0, 1);
    }


    public static string VolumeParameter(double volume)
        => "volume: " + ToDecibels(volume).ToString("0.000000", CultureInfo.InvariantCulture) + "\r\n";


    /// <summary>Parses "name: value" lines of a text/parameters body.</summary>
    public static Dictionary<string, string> ParseParameters(string body)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in body.Split('\n').Select(x => x.Trim()).Where(x => x.Contains(':')))
        {
            var idx = line.IndexOf(':');
            result[line[..idx].Trim()] = line[(idx + 1)..].Trim();
        }
        return result;
    }
}
