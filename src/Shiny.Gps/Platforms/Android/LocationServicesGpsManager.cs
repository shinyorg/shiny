using System;
using System.Threading.Tasks;
using Android.Locations;
using Android.OS;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shiny.Extensions.Stores;
using AContext = Android.Content.Context;

namespace Shiny.Locations;


public class LocationServicesGpsManager : AbstractGpsManager
{
    readonly LocationManager client;
    public LocationServicesGpsManager(
        AndroidPlatform platform,
        [FromKeyedServices(StoreKeys.Default)] IKeyValueStore store,
        ILogger<LocationServicesGpsManager> logger
    ) : base(platform, store, logger)
        => this.client = platform.GetSystemService<LocationManager>(AContext.LocationService);


    public override Task<GpsReading?> GetLastReading(TimeSpan? timeout = null)
    {
        var criteria = new Criteria
        {
            BearingRequired = false,
            AltitudeRequired = false,
            SpeedRequired = false
        };
        // Accuracy - Coarse, Fine, Low, Medium, High, NoRequirement
        //criteria.Accuracy = Accuracy.Coarse
        //criteria.HorizontalAccuracy = Accuracy.Coarse
        //SpeedRequired
        //criteria.SpeedAccuracy = Accuracy.Coarse;
        //BearingRequired
        //criteria.BearingAccuracy = Accuracy.Coarse;
        //criteria.VerticalAccuracy = Accuracy.Coarse
        // no enabled provider (location off, or no permission) - there is no last reading to give
        var provider = this.client.GetBestProvider(criteria, true);
        if (provider == null)
            return Task.FromResult<GpsReading?>(null);

        var location = this.client.GetLastKnownLocation(provider);
        return Task.FromResult(location?.FromNative());
    }


    protected override Task RequestLocationUpdates(AndroidGpsRequest request)
    {
        var criteria = new Criteria
        {
            BearingRequired = true,
            AltitudeRequired = true,
            SpeedRequired = true
        };

        // batching (GpsRequest.MaxBatchDelay) needs the Android 12 LocationRequest overload; the platform
        // delivers a batch to ILocationListener.onLocationChanged(List), whose default implementation hands
        // each location, oldest first, to ShinyLocationCallback.OnLocationChanged(Location)
        if (
            request.MaxBatchDelay is { } maxDelay &&
            maxDelay > TimeSpan.Zero &&
            OperatingSystem.IsAndroidVersionAtLeast(31)
        )
        {
            // the platform's own fused provider (Android 12+) when the device has one
            var provider = this.client.HasProvider(LocationManager.FusedProvider)
                ? LocationManager.FusedProvider
                : LocationManager.GpsProvider;
            var nativeRequest = new LocationRequest.Builder(request.IntervalMillis)
                .SetMinUpdateDistanceMeters((float)request.DistanceFilterMeters)
                .SetMaxUpdateDelayMillis((long)maxDelay.TotalMilliseconds)
                .Build();

            this.client.RequestLocationUpdates(
                provider,
                nativeRequest,
                this.Platform.AppContext.MainExecutor!,
                this.Callback
            );
            return Task.CompletedTask;
        }

        this.client.RequestLocationUpdates(
            request.IntervalMillis,
            (float)request.DistanceFilterMeters,
            criteria,
            this.Callback,
            Looper.MainLooper
        );
        return Task.CompletedTask;
    }


    protected override Task RemoveLocationUpdates()
    {
        this.client.RemoveUpdates(this.Callback);
        return Task.CompletedTask;
    }
}
