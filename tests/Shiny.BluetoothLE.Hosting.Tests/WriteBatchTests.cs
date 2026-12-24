using Shiny.BluetoothLE.Hosting.Infrastructure;
using Xunit;

namespace Shiny.BluetoothLE.Hosting.Tests;


public class WriteBatchTests
{
    sealed class Target;


    [Fact]
    public void WriteWithoutResponsePackets_AreEachDeliveredInOrder()
    {
        // CoreBluetooth can batch several write-without-response packets for one characteristic, all at offset 0
        var target = new Target();
        var writes = WriteBatch.Assemble<Target>([
            (target, 0, [1, 2, 3]),
            (target, 0, [4]),
            (target, 0, [5, 6])
        ])!;

        Assert.Equal(3, writes.Count);
        Assert.Equal(new byte[] { 1, 2, 3 }, writes[0].Value);
        Assert.Equal(new byte[] { 4 }, writes[1].Value);
        Assert.Equal(new byte[] { 5, 6 }, writes[2].Value);
        Assert.All(writes, x => Assert.Equal(0, x.Offset));
    }


    [Fact]
    public void LongWriteParts_AreJoined()
    {
        var target = new Target();
        var write = Assert.Single(WriteBatch.Assemble<Target>([
            (target, 0, [1, 2]),
            (target, 2, [3, 4]),
            (target, 4, [5])
        ])!);

        Assert.Equal(0, write.Offset);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, write.Value);
    }


    [Fact]
    public void LongWritesToTwoCharacteristics_AreJoinedPerCharacteristic()
    {
        var a = new Target();
        var b = new Target();
        var writes = WriteBatch.Assemble<Target>([
            (a, 0, [1]),
            (b, 0, [9]),
            (a, 1, [2]),
            (b, 1, [8])
        ])!;

        Assert.Equal(2, writes.Count);
        Assert.Same(a, writes[0].Target);
        Assert.Equal(new byte[] { 1, 2 }, writes[0].Value);
        Assert.Same(b, writes[1].Target);
        Assert.Equal(new byte[] { 9, 8 }, writes[1].Value);
    }


    [Fact]
    public void APartThatDoesNotContinueTheLastWrite_IsAWriteOfItsOwn()
    {
        var target = new Target();
        var writes = WriteBatch.Assemble<Target>([
            (target, 0, [1, 2]),
            (target, 5, [3])
        ])!;

        Assert.Equal(2, writes.Count);
        Assert.Equal(5, writes[1].Offset);
    }


    [Fact]
    public void AnEmptyPacket_IsNotJoinedToTheNext()
    {
        var target = new Target();
        var writes = WriteBatch.Assemble<Target>([
            (target, 0, []),
            (target, 0, [1])
        ])!;

        Assert.Equal(2, writes.Count);
    }


    [Fact]
    public void BeyondTheLongestAttribute_RefusesTheBatch()
    {
        var target = new Target();
        Assert.Null(WriteBatch.Assemble<Target>([
            (target, 0, new byte[300]),
            (target, 300, new byte[300])
        ]));
        Assert.Null(WriteBatch.Assemble<Target>([(target, -1, [1])]));
    }
}
