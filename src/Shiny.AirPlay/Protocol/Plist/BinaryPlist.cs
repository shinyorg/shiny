namespace Shiny.AirPlay.Protocol.Plist;


/// <summary>
/// Apple binary property lists (<c>bplist00</c>), as AirPlay 2 RTSP bodies (SETUP, SETPEERS, /info, ...) carry them.
/// Reflection-free: values are plain BCL types.
/// <list type="bullet">
/// <item><see cref="Write"/> takes dictionaries with string keys (<see cref="System.Collections.IDictionary"/>, e.g.
/// <c>Dictionary&lt;string, object&gt;</c>), lists/arrays (<see cref="System.Collections.IList"/>), string, bool,
/// sbyte/byte/short/ushort/int/uint/long/ulong (integer), float/double (real), byte[] / <see cref="ReadOnlyMemory{T}"/>
/// of byte (data) and <see cref="DateTime"/> / <see cref="DateTimeOffset"/> (date). Anything else, or null, throws
/// <see cref="NotSupportedException"/>.</item>
/// <item><see cref="Read"/> returns <c>Dictionary&lt;string, object&gt;</c>, <c>List&lt;object&gt;</c>, string, bool,
/// long (ulong only above <see cref="long.MaxValue"/>), double, byte[] and <see cref="DateTime"/> (UTC). UIDs come back
/// as long, sets as <c>List&lt;object&gt;</c>.</item>
/// </list>
/// </summary>
internal static class BinaryPlist
{
    internal static readonly byte[] Magic = "bplist00"u8.ToArray();

    /// <summary>The plist epoch: dates are seconds since 2001-01-01 00:00:00 UTC.</summary>
    internal static readonly DateTime Epoch = new(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);


    public static byte[] Write(object value) => BinaryPlistWriter.Write(value);


    public static object Read(ReadOnlySpan<byte> data) => BinaryPlistReader.Read(data);


    /// <summary>True when <paramref name="data"/> starts with the <c>bplist00</c> header.</summary>
    public static bool IsBinaryPlist(ReadOnlySpan<byte> data) => data.StartsWith(Magic);
}
