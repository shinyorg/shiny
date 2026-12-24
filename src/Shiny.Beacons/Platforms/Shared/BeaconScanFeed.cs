using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using Shiny.BluetoothLE;

namespace Shiny.Beacons;


/// <summary>
/// The one beacon scan that BLE-scan ranging, monitoring and Eddystone scanning share.
/// </summary>
/// <remarks>
/// <para>
/// Ranging, monitoring and Eddystone used to start a scan each. Android and Linux run only one scan at a time, so
/// ranging threw "There is already an active scan" while monitoring ran - and in the other order monitoring failed,
/// retried and failed again for as long as ranging lasted. Every consumer now subscribes here instead, and one
/// underlying scan feeds them all.
/// </para>
/// <para>
/// The scan runs with the most demanding configuration any consumer needs: low latency while anything ranges or
/// reads Eddystone, low power when everything is monitoring, filtered for whichever of iBeacon and Eddystone is
/// wanted. A consumer that needs more than the running scan gives restarts it straight away; when consumers leave and
/// the scan is wider than needed it is only narrowed after <see cref="NarrowDelay"/>, and starts are rate limited to
/// <see cref="MaxStartsPerWindow"/> per <see cref="StartWindow"/>. Android silently registers a scan that never
/// reports anything once an app passes 5 starts in 30 seconds, which would leave monitoring deaf while a ranging page
/// was opened and closed. A scan error is passed to every
/// consumer and the scan is forgotten, so the next subscriber starts a new scan rather than receiving the old error
/// (monitoring retries after its exit timeout).
/// </para>
/// <para>
/// There is one feed per <see cref="IBleManager"/>, created with the options of whichever manager asked first - in
/// an app they all come from the same registered <see cref="BeaconRangingOptions"/>.
/// </para>
/// </remarks>
internal sealed class BeaconScanFeed
{
    static readonly ConditionalWeakTable<IBleManager, BeaconScanFeed> feeds = new();

    readonly object sync = new();
    readonly List<Consumer> consumers = new();
    readonly IBleManager bleManager;
    readonly BeaconRangingOptions options;
    /// <summary>How long a scan wider than its consumers need keeps running before it is narrowed.</summary>
    internal static readonly TimeSpan NarrowDelay = TimeSpan.FromSeconds(10);
    /// <summary>The window Android counts scan starts over.</summary>
    internal static readonly TimeSpan StartWindow = TimeSpan.FromSeconds(30);
    /// <summary>Scan starts allowed per window - Android allows 5 per app; one is left for the app's own scans.</summary>
    internal const int MaxStartsPerWindow = 4;

    readonly Queue<DateTimeOffset> starts = new();
    Consumer[] snapshot = [];
    IDisposable? scan;
    ScanShape? scanShape;
    DateTimeOffset? narrowSince;
    ITimer? timer;
    int generation;


    BeaconScanFeed(IBleManager bleManager, BeaconRangingOptions options)
    {
        this.bleManager = bleManager;
        this.options = options;
    }


    /// <summary>The feed for a BLE manager.</summary>
    public static BeaconScanFeed For(IBleManager bleManager, BeaconRangingOptions options)
        => feeds.GetValue(bleManager, x => new BeaconScanFeed(x, options));


    /// <summary>
    /// Every iBeacon observation while subscribed.
    /// </summary>
    /// <param name="forMonitoring">
    /// True for a monitoring consumer, which is content with the low power scan; false for ranging.
    /// </param>
    public IObservable<Beacon> WhenBeaconSeen(bool forMonitoring) => Observable.Defer(() =>
    {
        // distance filtering state belongs to the subscription - the scan delivers serially
        var converter = new IBeaconConverter(this.options);
        return this
            .WhenScanResult(forMonitoring ? ConsumerKind.Monitoring : ConsumerKind.Ranging)
            .Select(converter.Convert)
            .Where(x => x != null)
            .Select(x => x!)
            .Finally(converter.Clear);
    });


    /// <summary>
    /// Every Eddystone frame while subscribed.
    /// </summary>
    public IObservable<EddystoneFrame> WhenEddystoneFrame() => Observable.Defer(() =>
    {
        var converter = new EddystoneConverter(this.options);
        return this
            .WhenScanResult(ConsumerKind.Eddystone)
            .Select(converter.Convert)
            .Where(x => x != null)
            .Select(x => x!)
            .Finally(converter.Clear);
    });


    IObservable<ScanResult> WhenScanResult(ConsumerKind kind) => Observable.Create<ScanResult>(ob =>
    {
        var consumer = new Consumer(ob, kind);
        lock (this.sync)
        {
            this.consumers.Add(consumer);
            this.Reconcile();
        }

        return Disposable.Create(() =>
        {
            lock (this.sync)
            {
                if (this.consumers.Remove(consumer))
                    this.Reconcile();
            }
        });
    });


    // under the lock
    void Reconcile()
    {
        this.snapshot = this.consumers.ToArray();

        if (this.consumers.Count == 0)
        {
            // stopping costs nothing against the platform's start budget, so there is no reason to linger
            this.CancelTimer();
            this.narrowSince = null;
            this.StopScan();
            return;
        }

        var wanted = new ScanShape(
            LowPower: this.consumers.All(x => x.Kind == ConsumerKind.Monitoring),
            IBeacon: this.consumers.Any(x => x.Kind != ConsumerKind.Eddystone),
            Eddystone: this.consumers.Any(x => x.Kind == ConsumerKind.Eddystone)
        );
        var now = this.options.TimeProvider.GetUtcNow();

        if (wanted == this.scanShape)
        {
            this.CancelTimer();
            this.narrowSince = null;
            return;
        }

        DateTimeOffset due;
        if (this.scanShape != null && this.scanShape.Satisfies(wanted))
        {
            // the running scan still covers everyone - only narrow it once the change has settled, so a ranging page
            // opened and closed over and over doesn't restart the scan each time
            this.narrowSince ??= now;
            due = Max(this.narrowSince.Value + NarrowDelay, this.NextStartAllowed(now));
        }
        else
        {
            // a consumer needs more than the running scan gives - as soon as the start budget allows
            this.narrowSince = null;
            due = this.NextStartAllowed(now);
        }

        if (due <= now)
        {
            this.CancelTimer();
            this.narrowSince = null;
            this.Restart(wanted, now);
        }
        else
        {
            this.Schedule(due - now);
        }
    }


    // under the lock
    void Restart(ScanShape wanted, DateTimeOffset now)
    {
        // stopped before the next one starts - the platforms refuse a second concurrent scan
        this.StopScan();
        this.scanShape = wanted;
        var current = this.generation;
        this.starts.Enqueue(now);

        // IBleManager.Scan is cold - every subscribe is a new scan, so a failed one is never replayed
        var config = BeaconScanConfigFactory.CreateShared(wanted.LowPower, wanted.IBeacon, wanted.Eddystone, this.options);
        var sub = this.bleManager
            .Scan(config)
            .Subscribe(
                this.OnScanResult,
                ex => this.OnScanFailed(ex, current)
            );

        // the scan can fail inside Subscribe, and OnScanFailed has then already moved on
        if (this.generation == current)
            this.scan = sub;
        else
            sub.Dispose();
    }


    // under the lock
    void StopScan()
    {
        var previous = this.scan;
        this.scan = null;
        this.scanShape = null;
        this.generation++;
        previous?.Dispose();
    }


    // under the lock - Android silently registers a scan that never reports anything once an app has started
    // 5 within 30 seconds, so the feed keeps below that
    DateTimeOffset NextStartAllowed(DateTimeOffset now)
    {
        while (this.starts.Count > 0 && this.starts.Peek() + StartWindow <= now)
            this.starts.Dequeue();

        return this.starts.Count < MaxStartsPerWindow
            ? now
            : this.starts.Peek() + StartWindow;
    }


    // under the lock
    void Schedule(TimeSpan dueIn)
    {
        this.CancelTimer();
        this.timer = this.options.TimeProvider.CreateTimer(
            _ =>
            {
                lock (this.sync)
                {
                    this.timer?.Dispose();
                    this.timer = null;
                    this.Reconcile();
                }
            },
            null,
            dueIn,
            Timeout.InfiniteTimeSpan
        );
    }


    // under the lock
    void CancelTimer()
    {
        this.timer?.Dispose();
        this.timer = null;
    }


    static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;


    void OnScanResult(ScanResult result)
    {
        foreach (var consumer in Volatile.Read(ref this.snapshot))
            consumer.Observer.OnNext(result);
    }


    void OnScanFailed(Exception ex, int failedGeneration)
    {
        Consumer[] failed;
        lock (this.sync)
        {
            if (failedGeneration != this.generation)
                return;

            failed = this.consumers.ToArray();
            this.consumers.Clear();
            this.snapshot = [];
            this.scan = null;
            this.scanShape = null;
            this.narrowSince = null;
            this.CancelTimer();
            this.generation++;
        }

        foreach (var consumer in failed)
            consumer.Observer.OnError(ex);
    }


    enum ConsumerKind { Ranging, Monitoring, Eddystone }
    sealed record Consumer(IObserver<ScanResult> Observer, ConsumerKind Kind);
    sealed record ScanShape(bool LowPower, bool IBeacon, bool Eddystone)
    {
        /// <summary>True when a scan of this shape delivers everything a scan of <paramref name="other"/> would.</summary>
        public bool Satisfies(ScanShape other)
            => (!this.LowPower || other.LowPower)
            && (this.IBeacon || !other.IBeacon)
            && (this.Eddystone || !other.Eddystone);
    }
}
