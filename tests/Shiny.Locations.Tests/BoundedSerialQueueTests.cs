using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Shiny.Locations.Infrastructure;
using Xunit;

namespace Shiny.Locations.Tests;


public class BoundedSerialQueueTests
{
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);


    [Fact]
    public async Task Items_AreHandledOneAtATime_InOrder()
    {
        var handled = new ConcurrentQueue<int>();
        var concurrent = 0;
        var maxConcurrent = 0;
        var done = new TaskCompletionSource();

        var queue = new BoundedSerialQueue<int>(async i =>
        {
            var now = Interlocked.Increment(ref concurrent);
            maxConcurrent = Math.Max(maxConcurrent, now);
            await Task.Delay(1);
            handled.Enqueue(i);
            Interlocked.Decrement(ref concurrent);
            if (i == 49)
                done.TrySetResult();
        }, capacity: 100);

        for (var i = 0; i < 50; i++)
            queue.Enqueue(i);

        await done.Task.WaitAsync(Timeout);
        Assert.Equal(1, maxConcurrent);
        Assert.Equal(Enumerable.Range(0, 50), handled);
    }


    [Fact]
    public async Task SlowHandler_DropsOldestWaitingItems_AtCapacity()
    {
        var gate = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        var handled = new List<int>();
        var dropped = new List<int>();
        var done = new TaskCompletionSource();

        var queue = new BoundedSerialQueue<int>(async i =>
        {
            if (i == 0)
            {
                started.TrySetResult();
                await gate.Task;
            }
            handled.Add(i);
            if (i == 9)
                done.TrySetResult();
        }, capacity: 3, onDropped: dropped.Add);

        queue.Enqueue(0);
        await started.Task.WaitAsync(Timeout); // 0 is being handled and holds the queue up

        for (var i = 1; i < 10; i++)
            queue.Enqueue(i);

        Assert.Equal(3, queue.PendingCount);
        Assert.Equal([1, 2, 3, 4, 5, 6], dropped);

        gate.SetResult();
        await done.Task.WaitAsync(Timeout);
        Assert.Equal([0, 7, 8, 9], handled);
    }


    [Fact]
    public async Task FailingHandler_IsReported_AndTheQueueContinues()
    {
        var errors = new ConcurrentQueue<Exception>();
        var done = new TaskCompletionSource();

        var queue = new BoundedSerialQueue<int>(i =>
        {
            if (i == 0)
                throw new InvalidOperationException("boom");

            done.TrySetResult();
            return Task.CompletedTask;
        }, capacity: 10, onError: errors.Enqueue);

        queue.Enqueue(0);
        queue.Enqueue(1);

        await done.Task.WaitAsync(Timeout);
        var error = Assert.Single(errors);
        Assert.Equal("boom", error.Message);
    }


    [Fact]
    public async Task Queue_RestartsAfterGoingIdle()
    {
        var count = 0;
        var first = new TaskCompletionSource();
        var second = new TaskCompletionSource();

        var queue = new BoundedSerialQueue<int>(i =>
        {
            Interlocked.Increment(ref count);
            (i == 0 ? first : second).TrySetResult();
            return Task.CompletedTask;
        }, capacity: 1);

        queue.Enqueue(0);
        await first.Task.WaitAsync(Timeout);
        await Task.Delay(50);

        queue.Enqueue(1);
        await second.Task.WaitAsync(Timeout);
        Assert.Equal(2, count);
    }
}
