using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Shiny.Extensions.Stores;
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
        this.Callback = new ShinyLocationCallback
        {
            OnReading = this.OnReading
        };
    }


    // A batched LocationResult (GpsRequest.MaxBatchDelay) hands over many readings in one callback. Each one is
    // chained behind the previous so the delegates see them one at a time, in the order they were taken -
    // fire-and-forget per reading would run a whole batch's delegates at once, in any order.
    readonly object readingSync = new();
    Task readingTail = Task.CompletedTask;

    void OnReading(GpsReading reading)
    {
        lock (this.readingSync)
            this.readingTail = this.ProcessReading(this.readingTail, reading);
    }


    async Task ProcessReading(Task previous, GpsReading reading)
    {
        // ProcessReading never faults (everything below is caught), so awaiting the previous one cannot throw
        await previous.ConfigureAwait(false);
        try
        {
            this.GpsReadingReceived?.Invoke(this, reading);

            // a Realtime listener runs ShinyGpsService, which subscribes to GpsReadingReceived and runs the
            // delegates itself - without the service (None, Standard) nothing else would, so they run from here
            if (!ShinyGpsService.IsStarted)
            {
                await Shiny.Hosting.Host.ServiceProvider
                    .RunDelegates<IGpsDelegate>(x => x.OnReading(reading), this.logger)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Error processing GPS reading");
        }
    }


    public event EventHandler<GpsReading>? GpsReadingReceived;


    public virtual async void Start()
    {
        if (this.CurrentSettings is not { AutoRestart: true })
        {
            this.CurrentSettings = null;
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
        var status = AccessState.Denied;
        var result = await this.Platform.RequestPermissions(permissionSet.ToArray());

        if (result.IsGranted(P.AccessCoarseLocation))
        {
            status = AccessState.Available;

            if (permissionSet.Contains(P.AccessFineLocation) && !result.IsGranted(P.AccessFineLocation))
            {
                status = AccessState.Restricted;
            }

            if (permissionSet.Contains(P.AccessBackgroundLocation))
            {
                // bg permission must be requested independently from others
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
        if (this.CurrentListener.BackgroundMode == GpsBackgroundMode.Realtime && ShinyGpsService.IsStarted)
            this.Platform.StopService(typeof(ShinyGpsService));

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

        if (request.BackgroundMode == GpsBackgroundMode.Realtime && !ShinyGpsService.IsStarted)
            this.Platform.StartService(typeof(ShinyGpsService), android.StopForegroundServiceWithTask);

        await this.RequestLocationUpdates(android);
        this.CurrentSettings = android;
    }
}
