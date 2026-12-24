using Shiny.ScreenRecorder.Portal;
using Tmds.DBus.Protocol;
using Xunit;

namespace Shiny.ScreenRecorder.Tests;


/// <summary>
/// The routing between portal Request.Response signals and the calls waiting on them.
/// </summary>
public class PortalRequestWatcherTests
{
    static PortalResponse Response(uint code = 0) => new(code, new Dictionary<string, VariantValue>());


    [Fact]
    public async Task AResponseCompletesItsWaiter()
    {
        await using var watcher = new PortalRequestWatcher();
        var wait = watcher.Wait("/request/1", CancellationToken.None);

        watcher.Deliver("/request/1", Response(1));

        Assert.Equal(1u, (await wait).Code);
        Assert.Equal(0, watcher.PendingCount);
    }


    [Fact]
    public async Task AnEarlyResponseIsMatchedOnceThePathIsKnown()
    {
        await using var watcher = new PortalRequestWatcher();
        watcher.Deliver("/request/1", Response(2));

        Assert.Equal(2u, (await watcher.Wait("/request/1", CancellationToken.None)).Code);
        Assert.Equal(0, watcher.PendingCount);
    }


    [Fact]
    public async Task ACancelledWaitRemovesItsWaiter()
    {
        await using var watcher = new PortalRequestWatcher();
        using var cts = new CancellationTokenSource();
        var wait = watcher.Wait("/request/1", cts.Token);
        Assert.Equal(1, watcher.PendingCount);

        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
        Assert.Equal(0, watcher.PendingCount);
    }


    [Fact]
    public async Task UnclaimedResponsesAreBounded()
    {
        // the match rule also sees other clients' responses
        await using var watcher = new PortalRequestWatcher();
        for (var i = 0; i < 500; i++)
            watcher.Deliver($"/request/other/{i}", Response());

        Assert.True(watcher.PendingCount <= 32);
    }
}
