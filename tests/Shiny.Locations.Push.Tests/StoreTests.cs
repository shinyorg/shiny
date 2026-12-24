using Shiny.Locations.Infrastructure;

namespace Shiny.Locations.Push.Tests;


public class StoreTests : IDisposable
{
    readonly string dir = Directory.CreateTempSubdirectory("shinylp-store").FullName;
    public void Dispose() => Directory.Delete(this.dir, true);

    static LocationQueryRecord Record(string id, int secondsAfter, LocationQueryOutcome outcome = LocationQueryOutcome.Ok) => new(
        new LocationQuery(id, new Uri("https://api.example.com/r/" + id + "?sig=x%2By"), new Dictionary<string, string> { ["k"] = id }),
        outcome,
        outcome == LocationQueryOutcome.Ok ? Fixes.Full : null,
        Fixes.Timestamp.AddSeconds(secondsAfter),
        true
    );


    [Fact]
    public void DrainReturnsQueuedRecordsOnceAndKeepsThemRecent()
    {
        var store = new LocationQueryStore(this.dir, 50);
        store.Enqueue(Record("a", 1), LocationPushPlatform.Android);
        store.Enqueue(Record("b", 2, LocationQueryOutcome.Denied), LocationPushPlatform.Android);

        var drained = store.Drain(LocationPushPlatform.Android);
        Assert.Equal(["a", "b"], drained.Select(x => x.Query.QueryId));
        Assert.Empty(store.Drain(LocationPushPlatform.Android));

        var recent = store.GetRecent();
        Assert.Equal(["b", "a"], recent.Select(x => x.Query.QueryId));
        Assert.Equal(Record("a", 1).Fix, recent[1].Fix);
        Assert.Equal("https://api.example.com/r/a?sig=x%2By", recent[1].Query.ReplyUri.OriginalString);
        Assert.Equal("a", recent[1].Query.Data["k"]);
        Assert.Null(recent[0].Fix);
    }


    [Fact]
    public void RecentIsCapped()
    {
        var store = new LocationQueryStore(this.dir, 3);
        for (var i = 0; i < 5; i++)
            store.Enqueue(Record("r" + i, i), LocationPushPlatform.Android);

        store.Drain(LocationPushPlatform.Android);
        Assert.Equal(["r4", "r3", "r2"], store.GetRecent().Select(x => x.Query.QueryId));
    }


    [Fact]
    public void TornAndForeignLinesAreSkipped()
    {
        var store = new LocationQueryStore(this.dir, 50);
        store.Enqueue(Record("good", 1), LocationPushPlatform.Android);
        File.AppendAllText(Path.Combine(this.dir, "queue.jsonl"), "{\"queryId\":\"torn\",\"replyU\n{\"queryId\":\"x\",\"replyUri\":\"https://a/b\",\"outcome\":\"maybe\",\"at\":\"2026-12-23T10:15:30.123Z\"}\n\n");

        Assert.Equal(["good"], store.Drain(LocationPushPlatform.Android).Select(x => x.Query.QueryId));
    }


    [Fact]
    public void InterruptedDrainIsPickedUp()
    {
        var store = new LocationQueryStore(this.dir, 50);
        store.Enqueue(Record("left-over", 1), LocationPushPlatform.Android);
        File.Move(Path.Combine(this.dir, "queue.jsonl"), Path.Combine(this.dir, "queue.crashed.draining"));
        store.Enqueue(Record("new", 2), LocationPushPlatform.Android);

        Assert.Equal(["left-over", "new"], store.Drain(LocationPushPlatform.Android).Select(x => x.Query.QueryId));
        Assert.Empty(Directory.GetFiles(this.dir, "*.draining"));
    }


    [Fact]
    public void AppendAfterATornLineKeepsTheRecord()
    {
        // an append cut short (no trailing newline) must not glue the next record onto it
        var store = new LocationQueryStore(this.dir, 50);
        store.Enqueue(Record("before", 1), LocationPushPlatform.Android);
        File.AppendAllText(Path.Combine(this.dir, "queue.jsonl"), "{\"queryId\":\"torn\",\"replyU");
        store.Enqueue(Record("after", 2), LocationPushPlatform.Android);

        Assert.Equal(["before", "after"], store.Drain(LocationPushPlatform.Android).Select(x => x.Query.QueryId));
    }


    [Fact]
    public void DrainWaitsForTheQueueLock()
    {
        var store = new LocationQueryStore(this.dir, 50);
        store.Enqueue(Record("a", 1), LocationPushPlatform.Android);

        // the extension holding the lock (a separate open of queue.lock behaves the same as another process)
        var held = store.LockQueue();
        var drain = Task.Run(() => store.Drain(LocationPushPlatform.Android));
        Thread.Sleep(300);
        Assert.False(drain.IsCompleted);

        held.Dispose();
        Assert.True(drain.Wait(TimeSpan.FromSeconds(5)));
        Assert.Equal(["a"], drain.Result.Select(x => x.Query.QueryId));
    }


    [Fact]
    public void DrainGivesUpOnAStuckLock_AndLosesNothing()
    {
        var store = new LocationQueryStore(this.dir, 50);
        store.Enqueue(Record("a", 1), LocationPushPlatform.Android);

        using (store.LockQueue())
            Assert.ThrowsAny<IOException>(() => store.Drain(LocationPushPlatform.Android));

        Assert.Equal(["a"], store.Drain(LocationPushPlatform.Android).Select(x => x.Query.QueryId));
    }


    [Fact]
    public void NothingQueuedIsEmpty()
    {
        var store = new LocationQueryStore(Path.Combine(this.dir, "missing"), 50);
        Assert.Empty(store.Drain(LocationPushPlatform.Ios));
        Assert.Empty(store.GetRecent());
    }
}
