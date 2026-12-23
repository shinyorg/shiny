using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Gms.Common;
using Android.Gms.Location;
using Android.Locations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shiny.Extensions.Stores;
using Shiny.Locations.Infrastructure;
using P = Android.Manifest.Permission;
using GmsLocationRequest = Android.Gms.Location.LocationRequest;
using Task = System.Threading.Tasks.Task;

namespace Shiny.Locations;


/// <summary>
/// Visit monitoring on Android, which has no visit API: a low-power, batched location stream delivered to
/// <see cref="VisitBroadcastReceiver"/> through a PendingIntent (so it reaches a process the OS has killed) and
/// fed through <see cref="VisitDetector"/>.
/// </summary>
/// <remarks>
/// Google Play services' fused provider is used when available, at balanced-power priority (Wi-Fi and cell,
/// GPS only when nothing else is available). Without it the platform LocationManager's network provider is
/// used. Locations are batched (<see cref="VisitOptions.MaxBatchDelay"/>), so the app wakes a few times an hour.
/// </remarks>
public class VisitManager : IVisitManager, IShinyStartupTask
{
    public const string ReceiverName = "com.shiny.locations." + nameof(VisitBroadcastReceiver);
    public const string IntentAction = ReceiverName + ".INTENT_ACTION";
    const string IsStartedKey = "Shiny.Locations.VisitManager.IsStarted";
    const string StateKey = "Shiny.Locations.VisitManager.DetectorState";

    readonly AndroidPlatform platform;
    readonly IServiceProvider services;
    readonly IKeyValueStore store;
    readonly VisitOptions options;
    readonly ILogger logger;
    readonly SemaphoreSlim gate = new(1, 1);
    readonly VisitDetector detector;
    PendingIntent? pendingIntent;


    public VisitManager(
        AndroidPlatform platform,
        IServiceProvider services,
        [FromKeyedServices(StoreKeys.Default)] IKeyValueStore store,
        VisitOptions options,
        ILogger<IVisitManager> logger
    )
    {
        this.platform = platform;
        this.services = services;
        this.store = store;
        this.options = options;
        this.logger = logger;
        this.isStarted = store.Get<bool>(IsStartedKey);
        this.detector = new VisitDetector(options, store.Get<VisitDetectorState>(StateKey));
    }


    // the PendingIntent registration outlives the process, so the flag has to as well
    bool isStarted;
    public bool IsStarted
    {
        get => this.isStarted;
        private set
        {
            this.isStarted = value;
            if (value)
                this.store.Set(IsStartedKey, true);
            else
                this.store.Remove(IsStartedKey);
        }
    }


    public async Task<AccessState> RequestAccess()
    {
        var result = await this.platform
            .RequestPermissions(P.AccessCoarseLocation, P.AccessFineLocation)
            .ConfigureAwait(false);

        if (!result.IsGranted(P.AccessCoarseLocation))
            return AccessState.Denied;

        // approximate location (~2 km) is far coarser than a dwell radius - it runs, but poorly
        var status = result.IsGranted(P.AccessFineLocation)
            ? AccessState.Available
            : AccessState.Restricted;

        if (OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            // background location must be requested on its own, after foreground location
            var bg = await this.platform.RequestAccess(P.AccessBackgroundLocation).ConfigureAwait(false);
            if (bg != AccessState.Available)
                status = AccessState.Restricted;
        }
        return status;
    }


    public async Task Start()
    {
        if (this.IsStarted)
            return;

        if (this.platform.GetCurrentPermissionStatus(P.AccessCoarseLocation) != AccessState.Available)
            throw new InvalidOperationException("Visit monitoring needs location access - call RequestAccess first");

        await this.RequestUpdates().ConfigureAwait(false);
        this.IsStarted = true;
    }


    public async Task Stop()
    {
        if (!this.IsStarted)
            return;

        if (UsePlayServices())
        {
            await LocationServices
                .GetFusedLocationProviderClient(this.platform.AppContext)
                .RemoveLocationUpdates(this.GetPendingIntent())
                .ToTask()
                .ConfigureAwait(false);
        }
        else
        {
            this.LocationManager.RemoveUpdates(this.GetPendingIntent());
        }

        await this.gate.WaitAsync().ConfigureAwait(false);
        try
        {
            this.detector.Reset();
            this.store.Remove(StateKey);
        }
        finally
        {
            this.gate.Release();
        }
        this.IsStarted = false;
    }


    async void IShinyStartupTask.Start()
    {
        VisitBroadcastReceiver.Process = this.Process;
        if (!this.IsStarted)
            return;

        try
        {
            // dropped on reboot and app update - registering the same PendingIntent again just replaces it
            await this.RequestUpdates().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            this.logger.LogWarning(ex, "Failed to restart visit monitoring");
        }
    }


    async Task Process(Intent intent)
    {
        var readings = ExtractLocations(intent)
            .Select(x => x.FromNative())
            .OrderBy(x => x.Timestamp)
            .ToList();

        var visits = new List<LocationVisit>();
        await this.gate.WaitAsync().ConfigureAwait(false);
        try
        {
            // a late batch after Stop still arrives - drop it
            if (this.IsStarted)
            {
                visits.AddRange(readings
                    .Select(this.detector.Process)
                    .OfType<LocationVisit>()
                );

                // saved before the delegates run: a delegate that takes the process down loses a visit rather
                // than reporting it twice
                this.store.Set(StateKey, this.detector.State);
            }
        }
        finally
        {
            this.gate.Release();
        }

        foreach (var visit in visits)
        {
            await this.services
                .RunDelegates<IVisitDelegate>(x => x.OnVisit(visit), this.logger)
                .ConfigureAwait(false);
        }
    }


    Task RequestUpdates()
    {
        var intervalMs = (long)Math.Max(1000, this.options.SampleInterval.TotalMilliseconds);
        var batchMs = (long)Math.Max(0, this.options.MaxBatchDelay.TotalMilliseconds);

        if (UsePlayServices())
        {
            var builder = new GmsLocationRequest.Builder(Priority.PriorityBalancedPowerAccuracy, intervalMs)
                .SetGranularity(Granularity.GranularityPermissionLevel);

            if (batchMs > 0)
                builder = builder.SetMaxUpdateDelayMillis(batchMs);

            return LocationServices
                .GetFusedLocationProviderClient(this.platform.AppContext)
                .RequestLocationUpdates(builder.Build(), this.GetPendingIntent())
                .ToTask();
        }

        var provider = this.LocationManager.IsProviderEnabled(Android.Locations.LocationManager.NetworkProvider)
            ? Android.Locations.LocationManager.NetworkProvider
            : Android.Locations.LocationManager.GpsProvider;

        if (OperatingSystem.IsAndroidVersionAtLeast(31))
        {
            var builder = new Android.Locations.LocationRequest.Builder(intervalMs)
                .SetQuality((int)LocationRequestQuality.BalancedPowerAccuracy);

            if (batchMs > 0)
                builder = builder.SetMaxUpdateDelayMillis(batchMs);

            this.LocationManager.RequestLocationUpdates(provider, builder.Build(), this.GetPendingIntent());
        }
        else
        {
            this.LocationManager.RequestLocationUpdates(provider, intervalMs, 0f, this.GetPendingIntent());
        }
        return Task.CompletedTask;
    }


    static IEnumerable<Location> ExtractLocations(Intent intent)
    {
        // fused provider
        if (LocationResult.HasResult(intent))
            return LocationResult.ExtractResult(intent)?.Locations ?? [];

        // LocationManager - a batch on Android 12+, otherwise one location
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            var batch = intent.GetParcelableArrayExtra(Android.Locations.LocationManager.KeyLocations, Java.Lang.Class.FromType(typeof(Location)));
            if (batch != null)
                return batch.OfType<Location>();

            var one = intent.GetParcelableExtra(Android.Locations.LocationManager.KeyLocationChanged, Java.Lang.Class.FromType(typeof(Location))) as Location;
            return one == null ? [] : [one];
        }

        if (OperatingSystem.IsAndroidVersionAtLeast(31))
        {
            var batch = intent.GetParcelableArrayExtra(Android.Locations.LocationManager.KeyLocations);
            if (batch != null)
                return batch.OfType<Location>();
        }

        var single = intent.GetParcelableExtra(Android.Locations.LocationManager.KeyLocationChanged) as Location;
        return single == null ? [] : [single];
    }


    Android.Locations.LocationManager LocationManager
        => field ??= this.platform.GetSystemService<Android.Locations.LocationManager>(Context.LocationService);


    PendingIntent GetPendingIntent()
        // GetPendingIntentFlags makes it mutable on Android 12+ - the OS adds the locations to the intent it delivers
        => this.pendingIntent ??= this.platform.GetBroadcastPendingIntent<VisitBroadcastReceiver>(
            IntentAction,
            PendingIntentFlags.UpdateCurrent
        );


    static bool UsePlayServices()
        => GoogleApiAvailability.Instance.IsGooglePlayServicesAvailable(Application.Context) == ConnectionResult.Success;
}
