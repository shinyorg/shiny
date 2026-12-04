using Shiny.AirPlay.Protocol.Plist;
using Xunit;

namespace Shiny.AirPlay.Tests.Plist;


public class BinaryPlistTests
{
    [Fact]
    public void Read_PlutilScalars()
    {
        var root = Assert.IsType<Dictionary<string, object>>(BinaryPlist.Read(Convert.FromBase64String(BinaryPlistFixtures.Scalars)));

        Assert.Equal(15, root.Count);
        Assert.Equal("Living Room", root["name"]);
        Assert.Equal("Café ☕", root["unicode"]);
        Assert.Equal(0L, root["zero"]);
        Assert.Equal(200L, root["byte"]);
        Assert.Equal(1000L, root["short"]);
        Assert.Equal(100000L, root["int"]);
        Assert.Equal(1099511627776L, root["long"]);
        Assert.Equal(-42L, root["negative"]);
        Assert.Equal(ulong.MaxValue, root["big"]);
        Assert.Equal(44100.5, root["real"]);
        Assert.Equal(true, root["yes"]);
        Assert.Equal(false, root["no"]);
        Assert.Equal(Enumerable.Range(0, 18).Select(i => (byte)i).ToArray(), root["data"]);

        var date = Assert.IsType<DateTime>(root["date"]);
        Assert.Equal(new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc), date);
        Assert.Equal(DateTimeKind.Utc, date.Kind);

        var streams = Assert.IsType<List<object>>(root["streams"]);
        Assert.Equal(2, streams.Count);
        var stream = Assert.IsType<Dictionary<string, object>>(streams[0]);
        Assert.Equal(96L, stream["type"]);
        Assert.Equal(2L, stream["ct"]);
        Assert.Equal("abcdefghijklmnopqrstuvwxyz", streams[1]);
    }


    [Fact]
    public void Read_PlutilLargeArray_TwoByteRefs()
    {
        var data = Convert.FromBase64String(BinaryPlistFixtures.LargeArray);
        Assert.Equal(2, data[^25]); // object ref size in the trailer

        var list = Assert.IsType<List<object>>(BinaryPlist.Read(data));
        Assert.Equal(300, list.Count);
        for (var i = 0; i < list.Count; i++)
            Assert.Equal($"item{i}", list[i]);
    }


    [Fact]
    public void Write_ThenRead_RoundTripsEveryType()
    {
        var date = new DateTime(2025, 6, 7, 8, 9, 10, DateTimeKind.Utc);
        var value = new Dictionary<string, object>
        {
            ["ascii"] = "hello",
            ["unicode"] = "Größe 音楽",
            ["empty"] = "",
            ["long string"] = new string('x', 300),
            ["true"] = true,
            ["false"] = false,
            ["byte"] = (byte)7,
            ["int"] = 44100,
            ["uint"] = 4000000000u,
            ["long"] = long.MaxValue,
            ["min"] = long.MinValue,
            ["negative"] = -1,
            ["ulong small"] = 5UL,
            ["ulong big"] = ulong.MaxValue,
            ["double"] = 3.25,
            ["float"] = 1.5f,
            ["data"] = new byte[] { 1, 2, 3 },
            ["big data"] = new byte[1000],
            ["date"] = date,
            ["array"] = new object[] { 1, "two", new List<object> { 3.0 } },
            ["strings"] = new List<string> { "a", "b" },
            ["nested"] = new Dictionary<string, object> { ["deep"] = new Dictionary<string, object>() }
        };

        var root = Assert.IsType<Dictionary<string, object>>(BinaryPlist.Read(BinaryPlist.Write(value)));

        Assert.Equal(value.Count, root.Count);
        Assert.Equal("hello", root["ascii"]);
        Assert.Equal("Größe 音楽", root["unicode"]);
        Assert.Equal("", root["empty"]);
        Assert.Equal(new string('x', 300), root["long string"]);
        Assert.Equal(true, root["true"]);
        Assert.Equal(false, root["false"]);
        Assert.Equal(7L, root["byte"]);
        Assert.Equal(44100L, root["int"]);
        Assert.Equal(4000000000L, root["uint"]);
        Assert.Equal(long.MaxValue, root["long"]);
        Assert.Equal(long.MinValue, root["min"]);
        Assert.Equal(-1L, root["negative"]);
        Assert.Equal(5L, root["ulong small"]);
        Assert.Equal(ulong.MaxValue, root["ulong big"]);
        Assert.Equal(3.25, root["double"]);
        Assert.Equal(1.5, root["float"]);
        Assert.Equal(new byte[] { 1, 2, 3 }, root["data"]);
        Assert.Equal(new byte[1000], root["big data"]);
        Assert.Equal(date, root["date"]);

        var array = Assert.IsType<List<object>>(root["array"]);
        Assert.Equal(1L, array[0]);
        Assert.Equal("two", array[1]);
        Assert.Equal(3.0, Assert.IsType<List<object>>(array[2])[0]);
        Assert.Equal(["a", "b"], Assert.IsType<List<object>>(root["strings"]));

        var nested = Assert.IsType<Dictionary<string, object>>(root["nested"]);
        Assert.Empty(Assert.IsType<Dictionary<string, object>>(nested["deep"]));
    }


    [Theory]
    [InlineData(0L, "1000")]
    [InlineData(255L, "10ff")]
    [InlineData(256L, "110100")]
    [InlineData(65536L, "1200010000")]
    [InlineData(4294967296L, "130000000100000000")]
    [InlineData(-1L, "13ffffffffffffffff")]
    public void Write_IntegerEncoding(long value, string expectedObject)
    {
        var bytes = BinaryPlist.Write(value);
        var expected = Convert.FromHexString(expectedObject);
        Assert.Equal(expected, bytes.AsSpan(8, expected.Length).ToArray());
    }


    [Fact]
    public void Write_StringEncodings()
    {
        Assert.Equal("53616263", Convert.ToHexStringLower(BinaryPlist.Write("abc").AsSpan(8, 4)));
        Assert.Equal("6100e9", Convert.ToHexStringLower(BinaryPlist.Write("é").AsSpan(8, 3)));

        // 15 characters or more: 0x5F then an integer length
        var bytes = BinaryPlist.Write(new string('a', 20));
        Assert.Equal("5f1014", Convert.ToHexStringLower(bytes.AsSpan(8, 3)));
    }


    [Fact]
    public void Write_KnownDictionary_MatchesPlutilVerifiedBytes()
    {
        // these exact bytes were checked with `plutil -p` / `plutil -lint` on macOS while writing the writer
        var bytes = BinaryPlist.Write(new Dictionary<string, object>
        {
            ["type"] = 96,
            ["streams"] = new object[] { new Dictionary<string, object> { ["ct"] = 2, ["spf"] = 352 } },
            ["shk"] = new byte[] { 0xAA, 0xBB },
            ["isMedia"] = true,
            ["name"] = "Shiny"
        });
        Assert.Equal(KnownDictionary, Convert.ToHexStringLower(bytes));
    }


    const string KnownDictionary =
        "62706c6973743030d5010203040506070d0e0f54747970655773747265616d735373686b5769734d65646961546e616d" +
        "651060a108d2090a0b0c52637453737066100211016042aabb09555368696e7908131820242c3133353a3d414346494a" +
        "0000000000000101000000000000001000000000000000000000000000000050";


    [Fact]
    public void Write_ManyObjects_UsesTwoByteRefs()
    {
        var list = Enumerable.Range(0, 300).Select(i => (object)$"item{i}").ToList();
        var bytes = BinaryPlist.Write(list);
        Assert.Equal(2, bytes[^25]);
        Assert.Equal(list, Assert.IsType<List<object>>(BinaryPlist.Read(bytes)));
    }


    [Fact]
    public void Write_HugeArray_UsesFourByteRefs()
    {
        var list = Enumerable.Range(0, 70000).Select(i => (object)(long)i).ToList();
        var bytes = BinaryPlist.Write(list);
        Assert.Equal(4, bytes[^25]);
        Assert.Equal(4, bytes[^26]);
        Assert.Equal(list, Assert.IsType<List<object>>(BinaryPlist.Read(bytes)));
    }


    [Fact]
    public void Write_RejectsUnsupported()
    {
        Assert.Throws<NotSupportedException>(() => BinaryPlist.Write(Guid.NewGuid()));
        Assert.Throws<NotSupportedException>(() => BinaryPlist.Write(new Dictionary<string, object?> { ["x"] = null }));
        Assert.Throws<NotSupportedException>(() => BinaryPlist.Write(new Dictionary<int, object> { [1] = "x" }));
        Assert.Throws<NotSupportedException>(() => BinaryPlist.Write(new object[] { new Uri("http://x") }));
    }


    [Fact]
    public void Write_RejectsCycles()
    {
        var list = new List<object>();
        list.Add(list);
        Assert.Throws<NotSupportedException>(() => BinaryPlist.Write(list));
    }


    [Fact]
    public void Read_RejectsMalformed()
    {
        Assert.Throws<FormatException>(() => BinaryPlist.Read("not a plist at all, definitely not"u8));
        Assert.Throws<FormatException>(() => BinaryPlist.Read("bplist00"u8));

        var good = BinaryPlist.Write(new Dictionary<string, object> { ["a"] = "b" });
        Assert.Throws<FormatException>(() => BinaryPlist.Read(good.AsSpan(0, good.Length - 1)));

        var badRef = (byte[])good.Clone();
        badRef[^9] = 0xFF; // offset table offset now points past the data
        Assert.Throws<FormatException>(() => BinaryPlist.Read(badRef));
    }


    [Fact]
    public void IsBinaryPlist_ChecksHeader()
    {
        Assert.True(BinaryPlist.IsBinaryPlist(BinaryPlist.Write(true)));
        Assert.False(BinaryPlist.IsBinaryPlist("<?xml"u8));
    }
}
