using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;

namespace Shiny.BluetoothLE.Tests;


public class ToTaskTests
{
    [Fact]
    public async Task CompletesOnTheFirstValue()
    {
        var subject = new Subject<int>();
        var task = subject.ToTask();

        subject.OnNext(1);
        subject.OnNext(2);

        Assert.Equal(1, await task.WaitAsync(TimeSpan.FromSeconds(5)));
    }


    [Fact]
    public async Task CompletionWithoutAValue_Faults()
    {
        // an empty sequence (Windows ReadRssi) used to leave the task pending forever
        var task = Observable.Empty<int>().ToTask();

        await Assert.ThrowsAsync<InvalidOperationException>(() => task.WaitAsync(TimeSpan.FromSeconds(5)));
    }


    [Fact]
    public async Task Error_Faults()
    {
        var task = Observable.Throw<int>(new TimeoutException()).ToTask();
        await Assert.ThrowsAsync<TimeoutException>(() => task.WaitAsync(TimeSpan.FromSeconds(5)));
    }


    [Fact]
    public async Task AlreadyCancelledToken_DoesNotSubscribe()
    {
        var subscribed = false;
        var source = Observable.Create<int>(_ =>
        {
            subscribed = true;
            return Disposable.Empty;
        });

        var task = source.ToTask(new CancellationToken(true));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.False(subscribed);
    }


    [Fact]
    public async Task Cancellation_DisposesTheSubscription()
    {
        var disposed = false;
        var source = Observable.Create<int>(_ => () => disposed = true);
        using var cts = new CancellationTokenSource();

        var task = source.ToTask(cts.Token);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.True(disposed);
    }


    [Fact]
    public async Task Result_DisposesTheSubscription()
    {
        var disposed = false;
        var subject = new Subject<int>();
        var source = Observable.Create<int>(ob =>
        {
            var sub = subject.Subscribe(ob);
            return () =>
            {
                disposed = true;
                sub.Dispose();
            };
        });

        var task = source.ToTask();
        subject.OnNext(5);

        Assert.Equal(5, await task);
        Assert.True(disposed);
        Assert.False(subject.HasObservers);
    }


    [Fact]
    public async Task SynchronousValue_DuringSubscribe_StillDisposesTheSubscription()
    {
        var disposed = false;
        var source = Observable.Create<int>(ob =>
        {
            ob.OnNext(7);
            return () => disposed = true;
        });

        Assert.Equal(7, await source.ToTask());
        Assert.True(disposed);
    }
}
