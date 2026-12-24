using Shiny.BluetoothLE.Hosting.Infrastructure;
using Xunit;

namespace Shiny.BluetoothLE.Hosting.Tests;


public class PreparedWriteQueueTests
{
    sealed class Target;


    [Fact]
    public void Drain_AssemblesPartsInOffsetOrder()
    {
        var target = new Target();
        var queue = new PreparedWriteQueue<Target>();

        // the order parts arrive in does not matter, the offsets do
        Assert.True(queue.Add(target, 4, [5, 6, 7]));
        Assert.True(queue.Add(target, 0, [1, 2, 3, 4]));

        var write = Assert.Single(queue.Drain());
        Assert.Same(target, write.Target);
        Assert.Equal(0, write.Offset);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6, 7 }, write.Value);
        Assert.True(queue.IsEmpty);
    }


    [Fact]
    public void Drain_OneWritePerTarget_InFirstWrittenOrder()
    {
        var a = new Target();
        var b = new Target();
        var queue = new PreparedWriteQueue<Target>();

        queue.Add(b, 0, [9]);
        queue.Add(a, 0, [1]);
        queue.Add(b, 1, [8]);

        var writes = queue.Drain();
        Assert.Equal(2, writes.Count);
        Assert.Same(b, writes[0].Target);
        Assert.Equal(new byte[] { 9, 8 }, writes[0].Value);
        Assert.Same(a, writes[1].Target);
        Assert.Equal(new byte[] { 1 }, writes[1].Value);
    }


    [Fact]
    public void Drain_StartsAtLowestOffset()
    {
        var target = new Target();
        var queue = new PreparedWriteQueue<Target>();
        queue.Add(target, 10, [1, 2]);
        queue.Add(target, 12, [3]);

        var write = Assert.Single(queue.Drain());
        Assert.Equal(10, write.Offset);
        Assert.Equal(new byte[] { 1, 2, 3 }, write.Value);
    }


    [Fact]
    public void Add_RefusesPastMaxAttributeLength()
    {
        var target = new Target();
        var queue = new PreparedWriteQueue<Target>();

        Assert.True(queue.Add(target, 0, new byte[PreparedWriteQueue<Target>.MaxAttributeLength]));
        Assert.False(queue.Add(target, PreparedWriteQueue<Target>.MaxAttributeLength - 1, [1, 2]));
        Assert.False(queue.Add(target, -1, [1]));

        Assert.Equal(PreparedWriteQueue<Target>.MaxAttributeLength, Assert.Single(queue.Drain()).Value.Length);
    }


    [Fact]
    public void Clear_DiscardsEverything()
    {
        var queue = new PreparedWriteQueue<Target>();
        queue.Add(new Target(), 0, [1]);
        queue.Clear();

        Assert.True(queue.IsEmpty);
        Assert.Empty(queue.Drain());
    }
}
