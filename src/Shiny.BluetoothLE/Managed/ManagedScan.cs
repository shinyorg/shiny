using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Threading.Tasks;
using Shiny.Collections;

namespace Shiny.BluetoothLE.Managed;


public class ManagedScan(IBleManager bleManager) : IDisposable, IManagedScan
{
    readonly ShinySubject<(ManagedScanListAction Action, ManagedScanResult? ScanResult)> actionSubj = new();
    readonly BindingList<ManagedScanResult> list = new();
    CompositeDisposable? disposer;


    public IEnumerable<IPeripheral> GetConnectedPeripherals() => this.list
        .ToList() // copy
        .Where(x => x.Peripheral.Status == ConnectionState.Connected)
        .Select(x => x.Peripheral);


    public IObservable<(ManagedScanListAction Action, ManagedScanResult? ScanResult)> WhenScan() => this.actionSubj;

    public INotifyReadOnlyCollection<ManagedScanResult> Peripherals => this.list;
    public bool IsScanning { get; private set; }
    public TimeSpan BufferTimeSpan { get; private set; }
    public ScanConfig? ScanConfig { get; private set; }
    public IScheduler? Scheduler { get; private set; }
    public TimeSpan? ClearTime { get; private set; }


    public async Task Start(
        ScanConfig? scanConfig = null,
        Func<ScanResult, bool>? predicate = null,
        IScheduler? scheduler = null,
        TimeSpan? bufferTime = null,
        TimeSpan? clearTime = null
    )
    {
        if (this.IsScanning)
            throw new InvalidOperationException("A scan is already running");

        this.ScanConfig = scanConfig;
        this.Scheduler = scheduler;
        this.BufferTimeSpan = bufferTime ?? TimeSpan.FromSeconds(3);
        this.ClearTime = clearTime;

        var access = await bleManager
            .RequestAccess()
            .ToTask()
            .ConfigureAwait(false);

        access.Assert();
        this.actionSubj.OnNext((ManagedScanListAction.Clear, null));
        this.disposer = new();
        this.list.Clear();
        this.IsScanning = true;

        // kept in the disposer - discarded, Stop() never stopped the native scan and the next Start() failed with
        // "There is already an existing scan"
        bleManager
            .Scan(this.ScanConfig)
            .Buffer(this.BufferTimeSpan)
            .Where(x => x?.Any() ?? false)
            // .ObserveOnIf(this.Scheduler)
            .Subscribe(
                scanResults => this.OnScanResults(scanResults, predicate),
                this.actionSubj.OnError
            )
            .DisposedBy(this.disposer);

        if (clearTime != null)
        {
            Observable
                .Interval(TimeSpan.FromSeconds(10))
                // .ObserveOnIf(this.Scheduler)
                .Subscribe(
                    _ => this.OnCleanup(clearTime.Value),
                    ex =>
                    {
                        this.actionSubj.OnError(ex);
                        this.Stop();
                    }
                )
                .DisposedBy(this.disposer);
        }
    }


    void OnScanResults(IList<ScanResult> scanResults, Func<ScanResult, bool>? predicate)
    {
        var copy = this.list.ToList();
        var adds = new List<ManagedScanResult>();
        
        foreach (var scanResult in scanResults)
        {
            var show = predicate?.Invoke(scanResult!) ?? true;
            if (show)
            {
                var action = ManagedScanListAction.Update;
                var result = 
                    copy.FirstOrDefault(x => x.Peripheral.Equals(scanResult.Peripheral)) ?? 
                    adds.FirstOrDefault(x => x.Peripheral.Equals(scanResult.Peripheral));

                if (result == null)
                {
                    action = ManagedScanListAction.Add;
                    result = new ManagedScanResult(scanResult.Peripheral)
                    {
                        ServiceUuids = scanResult.AdvertisementData?.ServiceUuids,
                        ServiceData = scanResult.AdvertisementData?.ServiceData
                    };
                    adds.Add(result);
                }

                result.ManufacturerData = scanResult.AdvertisementData?.ManufacturerData;
                result.Name = scanResult.Peripheral.Name;
                result.LocalName = scanResult.AdvertisementData?.LocalName;
                result.Rssi = scanResult.Rssi;
                result.TxPower = scanResult.AdvertisementData?.TxPower;
                result.LastSeen = DateTimeOffset.UtcNow;
                result.FullAdvertisementData = scanResult.AdvertisementData;

                this.actionSubj.OnNext((action, result));
            }
        }

        if (adds.Count > 0)
            this.list.AddRange(adds);
    }
    

    void OnCleanup(TimeSpan clearTime)
    {
        var maxAge = DateTimeOffset.UtcNow.Subtract(clearTime);
        var remove = this.list.Where(x => x.LastSeen < maxAge).ToList();
        
        if (remove.Count > 0)
            this.list.RemoveRange(remove);

        foreach (var scanResult in remove)
            this.actionSubj.OnNext((ManagedScanListAction.Remove, scanResult));
    }
    

    public void Dispose()
    {
        this.Stop();
        this.list.Clear();
    }


    public void Stop()
    {
        this.disposer?.Dispose();
        this.disposer = null;
        this.IsScanning = false;
    }
}
