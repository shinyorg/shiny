using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Shiny.BluetoothLE.Infrastructure;

namespace Shiny.BluetoothLE;


public partial class Peripheral : INativePeripheral
{
    static readonly TimeSpan ConnectAttemptTimeout = TimeSpan.FromSeconds(8);
    static readonly TimeSpan SlowConnectWarningThreshold = TimeSpan.FromSeconds(2);
    static readonly TimeSpan DisconnectedCleanupDelay = TimeSpan.FromMilliseconds(1500);
    readonly BleManager manager;
    readonly ILogger logger;
    readonly Subject<ConnectionState> connSubj = new();
    readonly Subject<BleException> connFailedSubj = new();
    readonly Subject<Unit> servicesChangedSubj = new();
    readonly HashSet<GattDeviceService> trackedServices = new();
    readonly object connectSync = new();
    CancellationTokenSource? connectAttemptCts;
    CancellationTokenSource? delayedCleanupCts;
    IDisposable? connectSub;
    bool connectInProgress;
    bool pendingDisconnectedCleanup;
    int connectAttemptId;


    public Peripheral(BleManager manager, BluetoothLEDevice device, ILogger<IPeripheral> logger)
    {
        this.manager = manager;
        this.logger = logger;
        this.Native = device;
        this.BluetoothAddress = device.BluetoothAddress;
        this.Uuid = device.GetDeviceId().ToString();

        this.HookNativeEvents();
    }


    public BluetoothLEDevice? Native { get; private set; }
    public ulong BluetoothAddress { get; }
    object? INativePeripheral.NativeObject => this.Native;
    public DeviceInformation? DeviceInfo => this.Native?.DeviceInformation;
    public string Uuid { get; }
    public string? Name => this.Native?.Name;
    // A wrapper whose BluetoothLEDevice was released (CancelConnection) re-resolves it from BluetoothAddress on the next
    // Connect, so callers holding the IPeripheral can reconnect on it - and the manager keeps handing out the same one.
    internal bool CanReuse => true;
    GattSession? gattSession;


    // Refresh the underlying BluetoothLEDevice without replacing the wrapper.
    // Callers (scans, GetKnownPeripheral) hold IPeripheral references that must
    // survive a disconnect/reconnect cycle.
    internal void RefreshNative(BluetoothLEDevice newNative)
    {
        if (newNative == null)
            return;

        if (ReferenceEquals(this.Native, newNative))
            return;

        if (this.Native != null)
        {
            try
            {
                this.Native.ConnectionStatusChanged -= this.OnConnectionStatusChanged;
                this.Native.GattServicesChanged -= this.OnGattServicesChanged;
                this.Native.Dispose();
            }
            catch
            {
                // best effort
            }
        }

        this.Native = newNative;
        this.HookNativeEvents();
    }

    // GattSession.MaxPduSize is the negotiated ATT MTU (Windows usually settles on 247+); the payload is that minus the
    // ATT header. Without a session yet, assume the default link payload.
    public int Mtu
    {
        get
        {
            try
            {
                var pdu = this.gattSession?.MaxPduSize ?? 0;
                return pdu > BleConstants.AttHeaderSize
                    ? pdu - BleConstants.AttHeaderSize
                    : BleConstants.DefaultPayloadSize;
            }
            catch (ObjectDisposedException)
            {
                return BleConstants.DefaultPayloadSize;
            }
        }
    }


    public ConnectionState Status
    {
        get
        {
            if (this.Native == null)
                return ConnectionState.Disconnected;

            try
            {
                return this.Native.ConnectionStatus switch
                {
                    BluetoothConnectionStatus.Connected => ConnectionState.Connected,
                    _ => ConnectionState.Disconnected
                };
            }
            catch (ObjectDisposedException)
            {
                return ConnectionState.Disconnected;
            }
            catch (InvalidOperationException)
            {
                return ConnectionState.Disconnected;
            }
        }
    }


    public void Connect(ConnectionConfig? config = null)
    {
        if (this.IsNativeConnected())
            return;

        try
        {
            if (!this.StartConnectAttempt(out var connectToken))
            {
                this.logger.LogDebug("Connect already in progress for peripheral {Uuid}", this.Uuid);
                return;
            }

            var attemptId = Interlocked.Increment(ref this.connectAttemptId);
            this.connSubj.OnNext(ConnectionState.Connecting);
            var stopwatch = Stopwatch.StartNew();
            this.logger.LogDebug(
                "WIN-CONNECT-BEGIN: peripheral={PeripheralId}, attempt={AttemptId}, nativePresent={NativePresent}, nativeConnected={NativeConnected}, pendingCleanup={PendingCleanup}",
                this.DescribeIdentity(),
                attemptId,
                this.Native != null,
                this.IsNativeConnected(),
                this.pendingDisconnectedCleanup
            );

            // Windows BLE connections are implicit - they occur when you access GATT services
            // Calling GetGattServicesAsync forces the connection. We additionally acquire
            // a GattSession with MaintainConnection=true so the OS doesn't tear down the
            // link the moment we're idle.
            this.connectSub?.Dispose();
            this.connectSub = ObservableTask.FromAsync(async ct =>
            {
                if (this.Native == null)
                {
                    var device = await BluetoothLEDevice
                        .FromBluetoothAddressAsync(this.BluetoothAddress)
                        .AsTask(ct)
                        .ConfigureAwait(false);

                    if (device == null)
                        throw new BleException("Peripheral could not be found - it may be out of range or no longer paired");

                    this.RefreshNative(device);
                }

                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, connectToken);
                var result = await this.Native
                    .GetGattServicesAsync(BluetoothCacheMode.Uncached)
                    .AsTask(linkedCts.Token)
                    .ConfigureAwait(false);

                // The services are only fetched to bring the link up. Windows holds a link open while any
                // GattDeviceService is alive, and these were never tracked, so CancelConnection left the device
                // connected until the GC finalized them (and every reconnect leaked another set).
                foreach (var service in result.Services ?? [])
                    service.Dispose();

                if (result.Status != Windows.Devices.Bluetooth.GenericAttributeProfile.GattCommunicationStatus.Success)
                    throw new BleException($"Failed to connect: {result.Status}");

                await this.AcquireGattSessionAsync(linkedCts.Token).ConfigureAwait(false);

                return result.Status;
            })
            .Subscribe(
                _ =>
                {
                    stopwatch.Stop();

                    // Services were retrieved successfully - the link was up at least
                    // long enough for that. If ConnectionStatus reports Disconnected
                    // momentarily here, treat it as transient: the ConnectionStatusChanged
                    // handler will fire if it's a real disconnect and clean up properly.
                    this.LogConnectSuccess(stopwatch.Elapsed);
                    this.logger.LogDebug(
                        "WIN-CONNECT-SUCCESS: peripheral={PeripheralId}, attempt={AttemptId}, elapsedMs={ElapsedMs}, nativeConnected={NativeConnected}",
                        this.DescribeIdentity(),
                        attemptId,
                        stopwatch.Elapsed.TotalMilliseconds,
                        this.IsNativeConnected()
                    );
                    this.CancelDelayedCleanup();
                    this.connSubj.OnNext(ConnectionState.Connected);
                    this.manager.FirePeripheralStateChanged(this);
                    this.FinishConnectAttempt();
                },
                ex =>
                {
                    stopwatch.Stop();
                    this.logger.LogDebug(
                        "WIN-CONNECT-ERROR: peripheral={PeripheralId}, attempt={AttemptId}, elapsedMs={ElapsedMs}, errorType={ErrorType}, error={Error}",
                        this.DescribeIdentity(),
                        attemptId,
                        stopwatch.Elapsed.TotalMilliseconds,
                        ex.GetType().FullName,
                        ex.Message
                    );
                    this.HandleConnectFailure(ex, stopwatch.Elapsed);
                    this.FinishConnectAttempt();
                }
            );
        }
        catch (Exception ex)
        {
            this.HandleConnectFailure(ex, TimeSpan.Zero);
            this.FinishConnectAttempt();
        }
    }


    public void CancelConnection()
    {
        if (this.Native == null)
            return;

        this.connSubj.OnNext(ConnectionState.Disconnecting);
        this.connectSub?.Dispose();
        this.connectSub = null;
        this.CancelDelayedCleanup();
        this.CancelConnectAttempt();
        this.ReleaseNativeResources();
        this.FinishConnectAttempt();

        this.connSubj.OnNext(ConnectionState.Disconnected);
        this.manager.FirePeripheralStateChanged(this);
    }


    public IObservable<ConnectionState> WhenStatusChanged() => Observable.Create<ConnectionState>(ob =>
    {
        ob.OnNext(this.Status);
        return this.connSubj.Subscribe(ob.OnNext);
    })
    // the replayed current status and the native ConnectionStatusChanged event can report the same state twice
    .DistinctUntilChanged();


    public IObservable<BleException> WhenConnectionFailed() => this.connFailedSubj;


    public IObservable<Unit> WhenServicesChanged() => this.servicesChangedSubj;


    // Windows doesn't provide a way to read RSSI from a connected device - RSSI is only available
    // during scanning via the advertisement. An empty sequence here left ReadRssiAsync waiting forever.
    public IObservable<int> ReadRssi() => Observable.Throw<int>(
        new NotSupportedException("Windows exposes RSSI only on scan advertisements, not on a connected peripheral.")
    );


    void HookNativeEvents()
    {
        if (this.Native == null)
            return;

        this.Native.ConnectionStatusChanged += this.OnConnectionStatusChanged;
        this.Native.GattServicesChanged += this.OnGattServicesChanged;
    }


    void OnConnectionStatusChanged(BluetoothLEDevice sender, object args)
    {
        var state = sender.ConnectionStatus == BluetoothConnectionStatus.Connected
            ? ConnectionState.Connected
            : ConnectionState.Disconnected;
        var cleanupNow = false;

        this.logger.LogDebug("Peripheral {Uuid} connection status changed to {State}", this.Uuid, state);

        if (state == ConnectionState.Disconnected)
        {
            if (!this.ShouldDelayDisconnectedCleanup())
                cleanupNow = true;
        }

        this.connSubj.OnNext(state);
        this.manager.FirePeripheralStateChanged(this);

        if (cleanupNow)
            this.SoftCleanupOnDisconnect();
    }


    // Release per-connection resources (tracked services, notifications, GATT session)
    // but keep the wrapper and the underlying BluetoothLEDevice alive so callers
    // holding an IPeripheral reference can reconnect on the same instance. The OS
    // BluetoothLEDevice is identity-only; disposing it releases the connection
    // intent and orphans caller references unnecessarily on a transient drop.
    void SoftCleanupOnDisconnect()
    {
        this.CancelDelayedCleanup();
        this.logger.LogDebug("WIN-SOFT-CLEANUP-DISCONNECTED: peripheral={PeripheralId}", this.DescribeIdentity());
        this.ReleaseNativeResources(disposeNative: false);
    }


    void OnGattServicesChanged(BluetoothLEDevice sender, object args)
    {
        this.logger.LogDebug("Peripheral {Uuid} GATT services changed", this.Uuid);

        // rediscover on next use - the cached objects stay tracked (and are disposed) until the connection is released,
        // since an operation may still be using one
        lock (this.trackedServices)
        {
            this.serviceCache.Clear();
            this.characteristicCache.Clear();
            this.cacheGeneration++;
        }

        this.servicesChangedSubj.OnNext(Unit.Default);
    }


    protected void AssertConnection()
    {
        if (this.Native == null)
            throw new InvalidOperationException("Device is disposed");
    }


    protected GattDeviceService TrackService(GattDeviceService service)
    {
        lock (this.trackedServices)
            this.trackedServices.Add(service);

        return service;
    }


    void ReleaseNativeResources(bool disposeNative = true)
    {
        this.logger.LogDebug(
            "WIN-RELEASE-RESOURCES: peripheral={PeripheralId}, disposeNative={DisposeNative}, trackedServices={TrackedServices}, nativePresent={NativePresent}",
            this.DescribeIdentity(),
            disposeNative,
            this.trackedServices.Count,
            this.Native != null
        );
        this.connectSub?.Dispose();
        this.connectSub = null;

        // Only tear down the GattSession on a hard cleanup. Keeping it alive with
        // MaintainConnection=true after a transient drop lets the OS auto-reconnect
        // when the device returns in range.
        if (disposeNative)
        {
            var session = this.gattSession;
            this.gattSession = null;
            if (session != null)
            {
                try
                {
                    session.MaintainConnection = false;
                    session.Dispose();
                }
                catch
                {
                    // best effort
                }
            }
        }

        List<GattDeviceService> services;
        lock (this.trackedServices)
        {
            services = this.trackedServices.ToList();
            this.trackedServices.Clear();
            this.serviceCache.Clear();
            this.characteristicCache.Clear();
            this.cacheGeneration++;
        }

        foreach (var service in services)
        {
            try
            {
                // not service.Session - that is the device's shared GattSession, which a soft cleanup keeps alive
                service.Dispose();
            }
            catch
            {
                // best effort cleanup
            }
        }

        if (disposeNative && this.Native != null)
        {
            this.Native.ConnectionStatusChanged -= this.OnConnectionStatusChanged;
            this.Native.GattServicesChanged -= this.OnGattServicesChanged;
            this.logger.LogDebug("WIN-NATIVE-DISPOSE: peripheral={PeripheralId}", this.DescribeIdentity());
            this.Native.Dispose();
            this.Native = null;
        }
    }


    async Task AcquireGattSessionAsync(CancellationToken ct)
    {
        if (this.Native == null)
            return;

        if (this.gattSession != null)
        {
            try
            {
                this.gattSession.MaintainConnection = true;
            }
            catch (Exception ex)
            {
                this.logger.LogWarning(ex, "Failed to re-arm GattSession.MaintainConnection on peripheral {Uuid}", this.Uuid);
            }
            return;
        }

        try
        {
            var deviceId = BluetoothDeviceId.FromId(this.Native.DeviceId);
            var session = await GattSession
                .FromDeviceIdAsync(deviceId)
                .AsTask(ct)
                .ConfigureAwait(false);

            if (session == null)
            {
                this.logger.LogWarning("GattSession.FromDeviceIdAsync returned null for peripheral {Uuid}", this.Uuid);
                return;
            }

            session.MaintainConnection = true;
            this.gattSession = session;
            this.logger.LogDebug("WIN-SESSION-ACQUIRED: peripheral={PeripheralId}", this.DescribeIdentity());
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Acquiring a GattSession is best-effort - the connection will still work
            // without it, just less robustly. Don't fail the connect for this.
            this.logger.LogWarning(ex, "Could not acquire GattSession for peripheral {Uuid} - connection may drop on idle", this.Uuid);
        }
    }


    bool StartConnectAttempt(out CancellationToken connectToken)
    {
        lock (this.connectSync)
        {
            if (this.connectInProgress)
            {
                connectToken = CancellationToken.None;
                return false;
            }

            this.connectInProgress = true;
            this.pendingDisconnectedCleanup = false;
            this.connectAttemptCts?.Dispose();
            this.connectAttemptCts = new CancellationTokenSource(ConnectAttemptTimeout);
            connectToken = this.connectAttemptCts.Token;
            this.logger.LogDebug("WIN-CONNECT-STATE: peripheral={PeripheralId}, event=start_attempt", this.DescribeIdentity());
            return true;
        }
    }


    void FinishConnectAttempt()
    {
        var shouldCleanup = false;
        CancellationTokenSource? connectAttemptCts = null;

        lock (this.connectSync)
        {
            shouldCleanup = this.pendingDisconnectedCleanup;
            this.connectInProgress = false;
            this.pendingDisconnectedCleanup = false;
            connectAttemptCts = this.connectAttemptCts;
            this.connectAttemptCts = null;
        }

        this.logger.LogDebug(
            "WIN-CONNECT-STATE: peripheral={PeripheralId}, event=finish_attempt, shouldCleanup={ShouldCleanup}",
            this.DescribeIdentity(),
            shouldCleanup
        );

        connectAttemptCts?.Dispose();

        // A Disconnected seen mid-connect is often transient (the link comes straight back). This used to run the hard
        // cleanup - disposing the device and evicting the wrapper - right after a successful connect had reported
        // Connected. Only release per-connection resources, and only if the link really is down now.
        if (shouldCleanup && !this.IsNativeConnected())
            this.SoftCleanupOnDisconnect();
    }


    bool ShouldDelayDisconnectedCleanup()
    {
        lock (this.connectSync)
        {
            if (!this.connectInProgress)
                return false;

            this.pendingDisconnectedCleanup = true;
            this.logger.LogDebug("WIN-DISCONNECT-DELAY-CLEANUP: peripheral={PeripheralId}", this.DescribeIdentity());
            return true;
        }
    }


    void CancelConnectAttempt()
    {
        CancellationTokenSource? connectAttemptCts = null;

        lock (this.connectSync)
        {
            connectAttemptCts = this.connectAttemptCts;
        }

        try
        {
            connectAttemptCts?.Cancel();
        }
        catch
        {
            // best effort cancellation
        }
    }


    void LogConnectSuccess(TimeSpan elapsed)
    {
        if (elapsed >= SlowConnectWarningThreshold)
        {
            this.logger.LogWarning(
                "Peripheral {Uuid} connect completed slowly in {ElapsedMs}ms",
                this.Uuid,
                elapsed.TotalMilliseconds
            );
        }
        else
        {
            this.logger.LogDebug(
                "Peripheral {Uuid} connect completed in {ElapsedMs}ms",
                this.Uuid,
                elapsed.TotalMilliseconds
            );
        }
    }


    void HandleConnectFailure(Exception ex, TimeSpan elapsed)
    {
        var elapsedMs = elapsed == TimeSpan.Zero ? ConnectAttemptTimeout.TotalMilliseconds : elapsed.TotalMilliseconds;
        var connectException = ex as BleException ?? new BleException(ex.Message, ex);
        var hardCleanup = this.Native == null || ex.Message.Contains("disposed", StringComparison.OrdinalIgnoreCase);

        this.logger.LogWarning(
            ex,
            "Failed to connect to peripheral {Uuid} after {ElapsedMs}ms",
            this.Uuid,
            elapsedMs
        );

        this.connFailedSubj.OnNext(connectException);
        this.connSubj.OnNext(ConnectionState.Disconnected);

        if (hardCleanup)
        {
            this.ScheduleDisconnectedCleanup("connect_failure_hard");
        }
        else
        {
            // Keep the wrapper alive so the caller can retry on the same IPeripheral
            // reference. Just release per-connection resources.
            this.SoftCleanupOnDisconnect();
        }
    }


    // Hard cleanup: only invoked when the caller has explicitly given up on this
    // peripheral (CancelConnection / FinishConnectAttempt with pending hard cleanup).
    // Disposes the native device and removes the wrapper from the manager cache.
    void CleanupDisconnectedPeripheral()
    {
        this.CancelDelayedCleanup();
        this.logger.LogDebug("WIN-CLEANUP-DISCONNECTED: peripheral={PeripheralId}", this.DescribeIdentity());
        this.ReleaseNativeResources();
        this.manager.RemovePeripheral(this);
    }



    internal void DisposeForManagerRemoval()
    {
        this.CancelDelayedCleanup();
        this.CancelConnectAttempt();
        this.ReleaseNativeResources();
        this.FinishConnectAttempt();
    }

    void ScheduleDisconnectedCleanup(string reason)
    {
        if (this.Native == null || !this.connectInProgress)
        {
            this.CleanupDisconnectedPeripheral();
            return;
        }

        this.CancelDelayedCleanup();

        var cts = new CancellationTokenSource();
        this.delayedCleanupCts = cts;
        this.logger.LogDebug(
            "WIN-SCHEDULE-CLEANUP: peripheral={PeripheralId}, reason={Reason}, delayMs={DelayMs}",
            this.DescribeIdentity(),
            reason,
            DisconnectedCleanupDelay.TotalMilliseconds
        );

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(DisconnectedCleanupDelay, cts.Token).ConfigureAwait(false);
                if (!cts.IsCancellationRequested)
                    this.CleanupDisconnectedPeripheral();
            }
            catch (OperationCanceledException)
            {
            }
        }, cts.Token);
    }


    void CancelDelayedCleanup()
    {
        var cts = this.delayedCleanupCts;
        if (cts == null)
            return;

        this.delayedCleanupCts = null;
        try
        {
            cts.Cancel();
        }
        catch
        {
        }
        finally
        {
            cts.Dispose();
        }
    }


    string DescribeIdentity()
        => $"{this.Uuid}|{this.Name ?? "<no-name>"}|#{this.GetHashCode()}";


    bool IsNativeConnected()
    {
        if (this.Native == null)
            return false;

        try
        {
            return this.Native.ConnectionStatus == BluetoothConnectionStatus.Connected;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}
