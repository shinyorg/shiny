using Shiny.AirPlay.Protocol.Crypto;
using Xunit;

namespace Shiny.AirPlay.Tests.Crypto;


public class Tlv8Tests
{
    [Fact]
    public void Encode_WritesTypeLengthValue()
    {
        var bytes = Tlv8.Encode(
            (TlvType.State, [0x01]),
            (TlvType.Method, [0x00]),
            (TlvType.Identifier, "abc"u8.ToArray())
        );
        Assert.Equal("0601010001000103616263", Convert.ToHexStringLower(bytes));
    }


    [Fact]
    public void Encode_EmptyValue_WritesZeroLength()
    {
        Assert.Equal("0700", Convert.ToHexStringLower(Tlv8.Encode((TlvType.Error, []))));
    }


    [Fact]
    public void Encode_SplitsValuesOver255Bytes()
    {
        var value = Enumerable.Range(0, 600).Select(i => (byte)i).ToArray();
        var bytes = Tlv8.Encode((TlvType.PublicKey, value), (TlvType.State, [0x03]));

        Assert.Equal(600 + 3 * 2 + 3, bytes.Length);
        Assert.Equal(TlvType.PublicKey, bytes[0]);
        Assert.Equal(255, bytes[1]);
        Assert.Equal(TlvType.PublicKey, bytes[257]);
        Assert.Equal(255, bytes[258]);
        Assert.Equal(TlvType.PublicKey, bytes[514]);
        Assert.Equal(90, bytes[515]);
        Assert.Equal(TlvType.State, bytes[606]);
    }


    [Fact]
    public void Encode_ExactMultipleOf255_HasNoTrailingEmptyFragment()
    {
        var bytes = Tlv8.Encode((TlvType.Salt, new byte[510]));
        Assert.Equal(514, bytes.Length);
    }


    [Fact]
    public void Decode_MergesFragmentsAndRoundTrips()
    {
        var publicKey = Enumerable.Range(0, 384).Select(i => (byte)(i * 7)).ToArray();
        var proof = Enumerable.Range(0, 64).Select(i => (byte)i).ToArray();
        var bytes = Tlv8.Encode(
            (TlvType.State, [0x03]),
            (TlvType.PublicKey, publicKey),
            (TlvType.Proof, proof)
        );

        var items = Tlv8.Decode(bytes);
        Assert.Equal(3, items.Count);
        Assert.Equal([0x03], items[TlvType.State]);
        Assert.Equal(publicKey, items[TlvType.PublicKey]);
        Assert.Equal(proof, items[TlvType.Proof]);
    }


    [Fact]
    public void Decode_EmptyInput_IsEmpty()
    {
        Assert.Empty(Tlv8.Decode([]));
    }


    [Fact]
    public void Decode_TruncatedItem_Throws()
    {
        Assert.Throws<FormatException>(() => Tlv8.Decode([0x06]));
        Assert.Throws<FormatException>(() => Tlv8.Decode([0x06, 0x02, 0x01]));
        Assert.Throws<FormatException>(() => Tlv8.Decode([0x05, 0x01, 0xAA, 0x05]));
    }


    [Fact]
    public void Decode_SameTypeAfterAnotherType_ReplacesTheEarlierValue()
    {
        var items = Tlv8.Decode([0x01, 0x01, 0xAA, 0x01, 0x01, 0xBB, 0x06, 0x01, 0x02, 0x01, 0x01, 0xCC]);
        Assert.Equal([0xCC], items[0x01]);
        Assert.Equal([0x02], items[0x06]);
    }


    [Fact]
    public void Decode_ManyFragments_IsLinear()
    {
        // 16 MB in 255-byte fragments: re-copying the value per fragment would move ~500 GB
        var value = new byte[16 * 1024 * 1024];
        new Random(7).NextBytes(value);
        var encoded = Tlv8.Encode((TlvType.EncryptedData, value), (TlvType.State, [0x04]));

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var items = Tlv8.Decode(encoded);
        watch.Stop();

        Assert.Equal(value, items[TlvType.EncryptedData]);
        Assert.Equal([0x04], items[TlvType.State]);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"Decoding took {watch.Elapsed}");
    }
}
