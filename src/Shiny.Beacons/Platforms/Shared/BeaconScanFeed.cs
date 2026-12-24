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
/// The one iBeacon scan that BLE-scan ranging and monitoring share.
/// </summary>
/// <remarks>
/// <para>
/// Ranging and monitoring used to start a scan each. Android and Linux run only one scan at a time, so ranging
/// threw "There is already an active scan" while monitoring ran - and in the other order monitoring failed, retried
/// and failed again for as long as ranging lasted. Every consumer now subscribes here instead, and one underlying
/// scan feeds them all.
/// </para>
/// <para>
/// The scan runs with the most demanding configuration any consumer needs: the ranging (low latency) one while
/// anything is ranging, the monitoring (low power) one otherwise. When that changes the scan is restarted with the
/// new configuration. A scan error is passed to every consumer, which then subscribe again on their own terms
/// (monitoring retries after its exit timeout).
/// </para>
/// <para>
/// There is one feed per <see cref="IBleManager"/>, created with the options of whichever manager asked first - in
/// an app both come from the same registered <see cref="BeaconRangingOptions"/>.
/// </para>
/// </remarks>
internal sealed class BeaconScanFeed
{
    static readonly ConditionalWeakTable<IBleManager, BeaconScanFeed> feeds = new();

    readonly object sync = new();
    readonly List<Consumer> consumers = new();
    readonly IBleManager bleManager;
    readonly BeaconRangingOptions options;
    Consumer[] snapshot = [];
    IDisposable? scan;
    bool? scanIsForMonitoring;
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
    public IObservable<Beacon> WhenBeaconSeen(bool forMonitoring) => Observable.Create<Beacon>(ob =>
    {
        var consumer = new Consumer(ob, forMonitoring);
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

        bool? wanted = this.consumers.Count == 0
            ? null
            : this.consumers.All(x => x.ForMonitoring);

        if (wanted == this.scanIsForMonitoring)
            return;

        // stopped before the next one starts - the platforms refuse a second concurrent scan
        var previous = this.scan;
        this.scan = null;
        this.scanIsForMonitoring = wanted;
        var current = ++this.generation;
        previous?.Dispose();

        if (wanted == null)
            return;

        // a fresh scanner per scan: BleBeaconScanner publishes its scan, and a published sequence that failed
        // fails every later subscriber straight away instead of scanning again
        var scanner = new BleBeaconScanner(this.bleManager, this.options, BeaconScanConfigFactory.Create(wanted.Value, this.options));
        var sub = scanner
            .WhenBeaconSeen()
            .Subscribe(
                this.OnBeacon,
                ex => this.OnScanFailed(ex, current)
            );

        // the scan can fail inside Subscribe, and OnScanFailed has then already moved on
        if (this.generation == current)
            this.scan = sub;
        else
            sub.Dispose();
    }


    void OnBeacon(Beacon beacon)
    {
        foreach (var consumer in Volatile.Read(ref this.snapshot))
            consumer.Observer.OnNext(beacon);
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
            this.scanIsForMonitoring = null;
            this.generation++;
        }

        foreach (var consumer in failed)
            consumer.Observer.OnError(ex);
    }


    sealed record Consumer(IObserver<Beacon> Observer, bool ForMonitoring);
}
