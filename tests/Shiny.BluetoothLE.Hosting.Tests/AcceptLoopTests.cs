using Shiny.BluetoothLE.Hosting.Infrastructure;
using Xunit;

namespace Shiny.BluetoothLE.Hosting.Tests;


public class AcceptLoopTests
{
    static readonly TimeSpan NoDelay = TimeSpan.Zero;


    [Fact]
    public void PersistentFailure_GivesUp()
    {
        var attempts = 0;
        var reports = new List<(int Failures, bool GivingUp)>();

        AcceptLoop.Run(
            () =>
            {
                attempts++;
                throw new IOException("adapter gone");
            },
            (_, failures, givingUp) => reports.Add((failures, givingUp)),
            CancellationToken.None,
            NoDelay
        );

        Assert.Equal(AcceptLoop.MaxConsecutiveFailures, attempts);
        Assert.Equal(AcceptLoop.MaxConsecutiveFailures, reports.Count);
        Assert.True(reports[^1].GivingUp);
        Assert.All(reports.SkipLast(1), x => Assert.False(x.GivingUp));
    }


    [Fact]
    public void Success_ResetsFailureCount()
    {
        // fail, fail, accept, then fail until it gives up - the earlier failures must not count
        var attempts = 0;
        AcceptLoop.Run(
            () =>
            {
                attempts++;
                if (attempts == 3)
                    return true;

                throw new IOException();
            },
            (_, _, _) => { },
            CancellationToken.None,
            NoDelay
        );

        Assert.Equal(3 + AcceptLoop.MaxConsecutiveFailures, attempts);
    }


    [Fact]
    public void ListenerClosed_EndsLoop()
    {
        var attempts = 0;
        AcceptLoop.Run(() => ++attempts < 3, (_, _, _) => throw new InvalidOperationException("not a failure"), CancellationToken.None, NoDelay);
        Assert.Equal(3, attempts);
    }


    [Fact]
    public void ErrorAfterCancel_IsNotAFailure()
    {
        using var cts = new CancellationTokenSource();
        var failures = 0;

        AcceptLoop.Run(
            () =>
            {
                // closing the listener is what makes a blocked accept throw
                cts.Cancel();
                throw new IOException("listener closed");
            },
            (_, _, _) => failures++,
            cts.Token,
            NoDelay
        );

        Assert.Equal(0, failures);
    }


    [Fact]
    public void CancelDuringRetryDelay_EndsLoop()
    {
        using var cts = new CancellationTokenSource();
        var attempts = 0;

        var started = DateTime.UtcNow;
        AcceptLoop.Run(
            () =>
            {
                attempts++;
                cts.CancelAfter(50);
                throw new IOException();
            },
            (_, _, _) => { },
            cts.Token,
            TimeSpan.FromSeconds(30)
        );

        Assert.Equal(1, attempts);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
    }


    [Fact]
    public async Task Start_GivingUp_ClosesTheListenerAndFaults()
    {
        var closed = false;
        var task = AcceptLoop.Start(
            () => throw new IOException("adapter gone"),
            (_, _, _) => { },
            () => closed = true,
            CancellationToken.None,
            NoDelay
        );

        var ex = await Assert.ThrowsAsync<IOException>(() => task);
        Assert.Equal("adapter gone", ex.Message);
        Assert.True(closed);
    }


    [Fact]
    public async Task Start_ListenerClosed_Completes()
    {
        var closed = false;
        var task = AcceptLoop.Start(() => false, (_, _, _) => { }, () => closed = true, CancellationToken.None, NoDelay);

        await task;
        Assert.False(closed);
    }
}
