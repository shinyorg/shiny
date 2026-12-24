using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Shiny.Net.Wifi.NetworkManager;
using Xunit;

namespace Shiny.Net.Wifi.Tests;


/// <summary>
/// A NetworkManager match rule dies with its D-Bus connection, and a NetworkManager restart renumbers
/// its objects. These pin down that the Linux manager watches again after the bus drops, forgets the
/// device path, and gathers a burst of signals into one re-read.
/// </summary>
public class LinuxWifiResubscribeTests
{
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);


    [Fact]
    public async Task ALostConnectionIsWatchedAgainAndTheNetworkReRead()
    {
        var source = new FakeWatchSource();
        await using var wifi = new TestLinuxWifiManager(source);
        var seen = new List<string?>();
        EventHandler<WifiNetworkInfo?> handler = (_, info) => { lock (seen) seen.Add(info?.Ssid); };

        wifi.Changed += handler;
        await WaitFor(() => source.Attempts == 1 && Count(seen) == 1);
        var first = source.Watches[0];

        // the network moves while the bus is down, and the bus stays down for two attempts
        wifi.Ssid = "B";
        source.FailNext = 2;
        first.Drop();

        await WaitFor(() => source.Watches.Count == 2 && Count(seen) == 2);
        Assert.Equal(4, source.Attempts);
        Assert.True(first.Disposed);
        Assert.True(source.Forgotten > 0);
        lock (seen)
            Assert.Equal(["A", "B"], seen);

        wifi.Changed -= handler;
        await WaitFor(() => source.Watches[1].Disposed);
    }


    [Fact]
    public async Task NoLongerListeningStopsTheBackoff()
    {
        var source = new FakeWatchSource { FailNext = int.MaxValue };
        await using var wifi = new TestLinuxWifiManager(source);
        EventHandler<WifiNetworkInfo?> handler = (_, _) => { };

        wifi.Changed += handler;
        await WaitFor(() => source.Attempts >= 2);
        wifi.Changed -= handler;

        await Task.Delay(100);
        var attempts = source.Attempts;
        await Task.Delay(200);
        Assert.Equal(attempts, source.Attempts);
    }


    [Fact]
    public async Task ABurstOfSignalsIsReadOnce()
    {
        var source = new FakeWatchSource();
        await using var wifi = new TestLinuxWifiManager(source);
        EventHandler<WifiNetworkInfo?> handler = (_, _) => { };

        wifi.Changed += handler;
        await WaitFor(() => source.Watches.Count == 1 && wifi.Reads == 1);

        for (var i = 0; i < 50; i++)
            source.Raise();

        await WaitFor(() => wifi.Reads == 2);
        await Task.Delay(200);
        Assert.Equal(2, wifi.Reads);

        // and a later signal is still heard
        source.Raise();
        await WaitFor(() => wifi.Reads == 3);

        wifi.Changed -= handler;
    }


    static int Count(List<string?> seen)
    {
        lock (seen)
            return seen.Count;
    }


    static async Task WaitFor(Func<bool> condition)
    {
        var until = DateTime.UtcNow + Timeout;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "Timed out waiting for the condition");
            await Task.Delay(5);
        }
    }


    sealed class TestLinuxWifiManager : LinuxWifiManager
    {
        int reads;

        public TestLinuxWifiManager(INmWifiWatchSource source) : base(NullLogger<LinuxWifiManager>.Instance, source)
        {
            this.ResubscribeDelay = TimeSpan.FromMilliseconds(10);
            this.MaxResubscribeDelay = TimeSpan.FromMilliseconds(40);
            this.CoalesceDelay = TimeSpan.FromMilliseconds(50);
        }

        public volatile string Ssid = "A";
        public int Reads => Volatile.Read(ref this.reads);

        public override Task<WifiNetworkInfo?> GetCurrentNetwork(CancellationToken ct = default)
        {
            Interlocked.Increment(ref this.reads);
            return Task.FromResult<WifiNetworkInfo?>(new WifiNetworkInfo
            {
                InterfaceName = "wlan0",
                Ssid = this.Ssid,
                IpAddresses = [IPAddress.Parse("192.168.1.20")]
            });
        }
    }


    sealed class FakeWatch : IDisposable
    {
        readonly TaskCompletionSource<Exception?> lost = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public FakeWatch() => this.Watch = new NmWatch([this], this.lost.Task);

        public NmWatch Watch { get; }
        public volatile bool Disposed;

        public void Drop() => this.lost.TrySetResult(null);
        public void Dispose() => this.Disposed = true;
    }


    sealed class FakeWatchSource : INmWifiWatchSource
    {
        int attempts;
        int forgotten;
        Action? onChanged;

        public int Attempts => Volatile.Read(ref this.attempts);
        public int Forgotten => Volatile.Read(ref this.forgotten);
        public volatile int FailNext;
        public List<FakeWatch> Watches { get; } = new();

        public void Raise() => this.onChanged?.Invoke();

        public void ForgetDevice() => Interlocked.Increment(ref this.forgotten);

        public Task<NmWatch> Watch(Action onChanged, CancellationToken ct = default)
        {
            Interlocked.Increment(ref this.attempts);
            if (this.FailNext > 0)
            {
                this.FailNext--;
                return Task.FromException<NmWatch>(new InvalidOperationException("No system bus"));
            }
            this.onChanged = onChanged;
            var watch = new FakeWatch();
            lock (this.Watches)
                this.Watches.Add(watch);

            return Task.FromResult(watch.Watch);
        }
    }
}
