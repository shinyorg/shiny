using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Shiny.BluetoothLE;
using Shiny.Extensions.Stores.Repositories;
using P = Android.Manifest.Permission;

namespace Shiny.Beacons;


/// <summary>
/// Beacon region monitoring on Android: the shared scan engine, kept alive by a foreground service.
/// </summary>
/// <remarks>
/// Android has no OS-level beacon region API, so monitoring is the same BLE scan ranging uses, run
/// at low power with the enter/exit state machine on top. The only way to keep that scan running
/// once the app leaves the foreground is a foreground service with a visible notification.
/// </remarks>
public class AndroidBeaconMonitoringManager : BleScanBeaconMonitoringManager
{
    readonly AndroidPlatform platform;
    readonly ILogger logger;


    /// <summary>
    /// Creates the manager.
    /// </summary>
    public AndroidBeaconMonitoringManager(
        IBleManager bleManager,
        IRepository repository,
        IServiceProvider services,
        AndroidPlatform platform,
        BeaconRangingOptions options,
        ILogger<IBeaconMonitoringManager> logger
    ) : base(bleManager, repository, services, options, logger)
    {
        this.platform = platform;
        this.logger = logger;
    }


    /// <inheritdoc />
    public override void Start()
    {
        // the scan comes up in-process as well: Android 12+ refuses (and only logs) a foreground service start from
        // a process launched in the background - a push, a job, a broadcast - and monitoring then stayed off until
        // the user opened the app
        base.Start();

        try
        {
            // regions survive a restart, so monitoring has to come back up with the app
            if (this.GetMonitoredRegions().Count > 0)
                this.StartService();
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Failed to restart beacon monitoring");
        }
    }


    /// <inheritdoc />
    public override async Task<AccessState> RequestAccess()
    {
        var access = await base.RequestAccess().ConfigureAwait(false);
        access = await AndroidBeaconAccess.RequestLocationIfDeclared(this.platform, access).ConfigureAwait(false);
        if (access != AccessState.Available)
            return access;

        var result = await this.platform
            .RequestFilteredPermissions(
                new(P.ForegroundServiceConnectedDevice, 34, null),
                // not required - asked for so the service's own notification is actually visible
                new(P.PostNotifications, 33, null)
            )
            .ConfigureAwait(false);

        return result.IsSuccess() ? AccessState.Available : AccessState.Denied;
    }


    /// <inheritdoc />
    public override async Task StartMonitoring(BeaconRegion region)
    {
        await base.StartMonitoring(region).ConfigureAwait(false);
        this.StartService();
    }


    /// <inheritdoc />
    public override async Task StopMonitoring(string identifier)
    {
        await base.StopMonitoring(identifier).ConfigureAwait(false);

        if (this.GetMonitoredRegions().Count == 0)
            this.StopService();
    }


    /// <inheritdoc />
    public override async Task StopAllMonitoring()
    {
        await base.StopAllMonitoring().ConfigureAwait(false);
        this.StopService();
    }


    /// <summary>
    /// Called by the foreground service once it is running, to bring the scan up inside it.
    /// </summary>
    internal void OnServiceStarted()
    {
        bool wanted;
        lock (this.serviceLock)
        {
            this.startRequested = false;
            wanted = this.serviceWanted;
        }

        // a StopAllMonitoring that came in while this start was queued has its stop intent right behind it
        if (wanted)
            _ = this.StartScan();
    }


    /// <summary>
    /// Called by the foreground service as it stops.
    /// </summary>
    internal void OnServiceStopped()
    {
        bool restart;
        lock (this.serviceLock)
            restart = this.serviceWanted;

        if (restart)
        {
            // StopAllMonitoring then StartMonitoring: the start saw the service still running and sent nothing,
            // then this queued stop arrived - the regions are stored, so the service comes back up and the scan
            // (already running for the new region) is kept
            this.TryStartService();
            return;
        }
        _ = this.StopScan();
    }


    // What the app last asked for, rather than ShinyBeaconMonitoringService.IsStarted - that only flips once the
    // service's queued OnStart / OnStop runs on the main looper, so back-to-back stop/start calls read it stale and
    // left a stored region with no scan or service, or a service notification with no regions.
    readonly object serviceLock = new();
    bool serviceWanted;
    bool startRequested;


    void StartService()
    {
        bool send;
        lock (this.serviceLock)
        {
            this.serviceWanted = true;
            send = !this.startRequested && !ShinyBeaconMonitoringService.IsStarted;
            if (send)
                this.startRequested = true;
        }

        if (send)
            this.SendStart();
    }


    void TryStartService()
    {
        lock (this.serviceLock)
            this.startRequested = true;

        try
        {
            this.SendStart();
        }
        catch (Exception ex)
        {
            lock (this.serviceLock)
                this.startRequested = false;

            this.logger.LogError(ex, "Failed to restart the beacon monitoring service");
        }
    }


    void SendStart()
    {
        try
        {
            // stopWithTask: false - monitoring is meant to outlive the app being swiped away. With the default, the
            // service stopped on task removal and took the scan with it while the regions stayed stored.
            this.platform.StartService(typeof(ShinyBeaconMonitoringService), false);
        }
        catch
        {
            lock (this.serviceLock)
                this.startRequested = false;

            throw;
        }
    }


    void StopService()
    {
        bool send;
        lock (this.serviceLock)
        {
            this.serviceWanted = false;
            send = this.startRequested || ShinyBeaconMonitoringService.IsStarted;
        }

        if (send)
            this.platform.StopService(typeof(ShinyBeaconMonitoringService));
    }
}
