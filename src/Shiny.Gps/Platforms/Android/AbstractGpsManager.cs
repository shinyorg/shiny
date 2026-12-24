using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Shiny.Extensions.Stores;
using Shiny.Locations.Infrastructure;
using P = Android.Manifest.Permission;

namespace Shiny.Locations;


public abstract class AbstractGpsManager : IGpsManager, IShinyStartupTask
{
    const string CurrentSettingsKey = "Shiny.Locations.GpsManager.CurrentSettings";
    readonly IKeyValueStore store;
    readonly ILogger logger;


    protected AbstractGpsManager(AndroidPlatform platform, IKeyValueStore store, ILogger logger)
    {
        this.Platform = platform;
        this.store = store;
        this.logger = logger;
        this.currentSettings = store.Get<AndroidGpsRequest>(CurrentSettingsKey);

        // the OS can re-create ShinyGpsService (RedeliverIntent) after the process dies - it keeps running only
        // while a Realtime listener is (or is about to be) restored, see Start()
        this.realtimeServiceWanted = this.currentSettings is { BackgroundMode: GpsBackgroundMode.Realtime, AutoRestart: true };
        this.Callback = new ShinyLocationCallback
        {
            OnReading = this.OnReading
        };
    }


    // Readings are handed to the delegates one at a time, in the order they were taken (a batched LocationResult,
    // GpsRequest.MaxBatchDelay, hands over many at once). The backlog behind a slow delegate is bounded: past
    // MaxPendingDelegateReadings waiting readings, the oldest waiting one is dropped.
    internal const int MaxPendingDelegateReadings = 1000;
    BoundedSerialQueue<GpsReading>? delegateQueue;
    BoundedSerialQueue<GpsReading> DelegateQueue => this.delegateQueue ??= new(
        reading => Shiny.Hosting.Host.ServiceProvider.RunDelegates<IGpsDelegate>(x => x.OnReading(reading), this.logger),
        MaxPendingDelegateReadings,
        ex => this.logger.LogError(ex, "Error processing GPS reading"),
        dropped => this.logger.LogWarning("IGpsDelegate is falling behind - dropped the GPS reading taken at {Timestamp}", dropped.Timestamp)
    );


    void OnReading(GpsReading reading)
    {
        // raised right here, on the thread the location callback runs on (the main looper), as before batching
        try
        {
            this.GpsReadingReceived?.Invoke(this, reading);
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Error in GpsReadingReceived handler");
        }

        // the delegates always run from here - ShinyGpsService (Realtime) only keeps the process in the foreground,
        // so a reading is never delivered twice while the service is starting or stopping
        this.DelegateQueue.Enqueue(reading);
    }


    public event EventHandler<GpsReading>? GpsReadingReceived;


    public virtual async void Start()
    {
        if (this.CurrentSettings is not { AutoRestart: true })
        {
            this.CurrentSettings = null;
            this.StopGpsService();
            return;
        }
        if (!this.CanRestoreFromHere(this.CurrentSettings))
        {
            this.logger.LogWarning("The Realtime GPS listener can't be restored while the app is in the background without background location permission");
            this.CurrentSettings = null;
            this.StopGpsService();
            return;
        }
        try
        {
            await this.StartListenerInternal(this.CurrentSettings).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            this.logger.LogWarning(ex, "Failed to auto-start GPS");
            this.CurrentSettings = null; // remove the settings since it can't be autostarted
            this.StopGpsService();
        }
    }


    // Android 10+ gives a location foreground service started from the background (boot, a push, the OS
    // re-creating the service) no location access unless background location is granted - Android 14 throws
    // from startForeground and the process is killed - so a Realtime listener is only restored from the
    // foreground or with that permission
    bool CanRestoreFromHere(GpsRequest request)
    {
        if (request.BackgroundMode != GpsBackgroundMode.Realtime || !OperatingSystem.IsAndroidVersionAtLeast(29))
            return true;

        if (this.Platform.GetCurrentPermissionStatus(P.AccessBackgroundLocation) == AccessState.Available)
            return true;

        var info = new Android.App.ActivityManager.RunningAppProcessInfo();
        Android.App.ActivityManager.GetMyMemoryState(info);
        return info.Importance <= Android.App.Importance.Visible;
    }


    volatile bool realtimeServiceWanted;

    /// <summary>
    /// Whether ShinyGpsService should keep running - false once the Realtime listener is stopped or can't be
    /// restored, so a service the OS re-created or that was still starting stops itself.
    /// </summary>
    internal bool IsRealtimeServiceWanted => this.realtimeServiceWanted;


    void StopGpsService()
    {
        this.realtimeServiceWanted = false;

        // a service that hasn't run OnStart yet checks IsRealtimeServiceWanted when it does and stops itself
        if (!ShinyGpsService.IsStarted)
            return;

        try
        {
            this.Platform.StopService(typeof(ShinyGpsService));
        }
        catch (Exception ex)
        {
            this.logger.LogWarning(ex, "Failed to stop the GPS foreground service");
        }
    }


    protected ShinyLocationCallback Callback { get; }
    protected AndroidPlatform Platform { get; }

    AndroidGpsRequest? currentSettings;
    public AndroidGpsRequest? CurrentSettings
    {
        get => this.currentSettings;
        set
        {
            this.currentSettings = value;
            var bg = value?.BackgroundMode ?? GpsBackgroundMode.None;
            this.store.SetOrRemove(CurrentSettingsKey, bg != GpsBackgroundMode.None ? value : null);
        }
    }


    public GpsRequest? CurrentListener => this.currentSettings;


    public AccessState GetCurrentStatus(GpsRequest request)
    {
        var ps = this.GetPermissionSet(request);
        var states = ps.Select(this.Platform.GetCurrentPermissionStatus).ToList();
        if (states.Any(x => x == AccessState.Unknown))
            return AccessState.Unknown;

        if (states.All(x => x == AccessState.Available))
            return AccessState.Available;

        // TODO: what if fine is denied but coarse is good?  should be restricted
        return AccessState.Denied;
    }


    protected virtual List<string> GetPermissionSet(GpsRequest request)
    {
        // var realtime = request.BackgroundMode == GpsBackgroundMode.Realtime;
        var permissionSet = new List<string> { P.AccessCoarseLocation };

        if (request.RequestPreciseAccuracy)
            permissionSet.Add(P.AccessFineLocation);

        switch (request.BackgroundMode)
        {
            case GpsBackgroundMode.Standard:
                // just always request BG
                if (OperatingSystem.IsAndroidVersionAtLeast(29))
                    permissionSet.Add(P.AccessBackgroundLocation);
                break;

            case GpsBackgroundMode.Realtime:
                // just always request BG
                if (OperatingSystem.IsAndroidVersionAtLeast(31))
                    permissionSet.Add(P.ForegroundService);
                else if (OperatingSystem.IsAndroidVersionAtLeast(29))
                    permissionSet.Add(P.AccessBackgroundLocation);

                if (OperatingSystem.IsAndroidVersionAtLeast(33))
                    permissionSet.Add(P.PostNotifications);

                if (OperatingSystem.IsAndroidVersionAtLeast(34))
                    permissionSet.Add(AndroidPermissions.ForegroundServiceLocation);
                break;
        }
        return permissionSet;
    }

    public async Task<AccessState> RequestAccess(GpsRequest request)
    {
        var permissionSet = this.GetPermissionSet(request);

        // Android 11+ ignores (denies) the whole request when background location is asked for together with
        // the foreground permissions - it can only be requested on its own, once foreground access is granted
        var requestBackground = permissionSet.Remove(P.AccessBackgroundLocation);
        var status = AccessState.Denied;
        var result = await this.Platform.RequestPermissions(permissionSet.ToArray());

        if (result.IsGranted(P.AccessCoarseLocation))
        {
            status = AccessState.Available;

            if (permissionSet.Contains(P.AccessFineLocation) && !result.IsGranted(P.AccessFineLocation))
            {
                status = AccessState.Restricted;
            }

            if (requestBackground)
            {
                var bgResult = await this.Platform.RequestAccess(P.AccessBackgroundLocation);
                if (bgResult != AccessState.Available)
                    status = AccessState.Denied;
            }

            if (permissionSet.Contains(P.ForegroundService) && !result.IsGranted(P.ForegroundService))
                return AccessState.NotSetup;
        }

        //if (this.Platform.GetSystemService<LocationManager>(Context.LocationService)!.IsLocationEnabled)
        return status;
    }


    public virtual async Task StartListener(GpsRequest request)
    {
        if (this.CurrentListener != null)
            throw new InvalidOperationException("There is already a GPS listener running");

        await this.StartListenerInternal(request);
    }


    public virtual async Task StopListener()
    {
        if (this.CurrentListener == null)
            return;

        await this.RemoveLocationUpdates();
        this.Callback.ResetStationary();
        if (this.CurrentListener.BackgroundMode == GpsBackgroundMode.Realtime)
            this.StopGpsService();

        this.CurrentSettings = null;
    }


    public abstract Task<GpsReading?> GetLastReading(TimeSpan? timeout = null);
    protected abstract Task RequestLocationUpdates(AndroidGpsRequest request);
    protected abstract Task RemoveLocationUpdates();


    protected async Task StartListenerInternal(GpsRequest request)
    {
        request ??= new();
        if (request is not AndroidGpsRequest android)
            android = new AndroidGpsRequest(
                request.BackgroundMode,
                RequestPreciseAccuracy: request.RequestPreciseAccuracy,
                AutoRestart: request.AutoRestart
            )
            {
                MaxBatchDelay = request.MaxBatchDelay
            };

        this.Callback.StationaryMetersThreshold = android.StationaryMetersThreshold;
        this.Callback.StationarySecondsThreshold = android.StationarySecondsThreshold;

        var startedService = false;
        if (request.BackgroundMode == GpsBackgroundMode.Realtime)
        {
            this.realtimeServiceWanted = true;
            if (!ShinyGpsService.IsStarted)
            {
                this.Platform.StartService(typeof(ShinyGpsService), android.StopForegroundServiceWithTask);
                startedService = true;
            }
        }

        try
        {
            await this.RequestLocationUpdates(android);
        }
        catch
        {
            // don't leave a foreground service (and its notification) running for a listener that never started
            if (request.BackgroundMode == GpsBackgroundMode.Realtime)
            {
                this.realtimeServiceWanted = false;
                if (startedService || ShinyGpsService.IsStarted)
                {
                    try
                    {
                        this.Platform.StopService(typeof(ShinyGpsService));
                    }
                    catch (Exception ex)
                    {
                        this.logger.LogWarning(ex, "Failed to stop the GPS foreground service");
                    }
                }
            }

            throw;
        }
        this.CurrentSettings = android;
    }
}
