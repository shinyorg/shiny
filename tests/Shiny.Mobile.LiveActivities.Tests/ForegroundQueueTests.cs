namespace Shiny.LiveActivities.Tests;


/// <summary>
/// The Android foreground service runs on one activity's notification at a time: the first promoted holds it, the
/// rest wait in order and take over when the holder is released.
/// </summary>
public class ForegroundQueueTests
{
    [Fact]
    public void Empty_HasNoHolder()
    {
        var queue = new ForegroundQueue();
        Assert.Null(queue.Holder);
        Assert.Equal(0, queue.Count);
    }


    [Fact]
    public void FirstPromoted_BecomesHolder()
    {
        var queue = new ForegroundQueue();
        Assert.True(queue.Add("a"));
        Assert.Equal("a", queue.Holder);
    }


    [Fact]
    public void LaterPromoted_WaitsBehindHolder()
    {
        var queue = new ForegroundQueue();
        queue.Add("a");

        Assert.False(queue.Add("b"));
        Assert.Equal("a", queue.Holder);
        Assert.True(queue.Contains("b"));
    }


    [Fact]
    public void PromotingTwice_IsNoOp()
    {
        var queue = new ForegroundQueue();
        queue.Add("a");

        Assert.False(queue.Add("a"));
        Assert.Equal(1, queue.Count);
    }


    [Fact]
    public void RemovingHolder_MovesToNextInOrder()
    {
        var queue = new ForegroundQueue();
        queue.Add("a");
        queue.Add("b");
        queue.Add("c");

        Assert.True(queue.Remove("a"));
        Assert.Equal("b", queue.Holder);

        Assert.True(queue.Remove("b"));
        Assert.Equal("c", queue.Holder);
    }


    [Fact]
    public void RemovingWaiting_KeepsHolder()
    {
        var queue = new ForegroundQueue();
        queue.Add("a");
        queue.Add("b");

        Assert.False(queue.Remove("b"));
        Assert.Equal("a", queue.Holder);
        Assert.False(queue.Contains("b"));
    }


    [Fact]
    public void RemovingLastHolder_LeavesNoHolder()
    {
        var queue = new ForegroundQueue();
        queue.Add("a");

        Assert.True(queue.Remove("a"));
        Assert.Null(queue.Holder);
    }


    [Fact]
    public void RemovingUnknown_IsNoOp()
    {
        var queue = new ForegroundQueue();
        queue.Add("a");

        Assert.False(queue.Remove("x"));
        Assert.Equal("a", queue.Holder);
    }


    [Fact]
    public void Clear_ReleasesEveryone()
    {
        var queue = new ForegroundQueue();
        queue.Add("a");
        queue.Add("b");
        queue.Clear();

        Assert.Null(queue.Holder);
        Assert.False(queue.Contains("b"));
    }
}
