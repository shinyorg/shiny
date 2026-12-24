using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Android.Content;
using Android.Gms.Extensions;
using Android.Gms.Location;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shiny.Extensions.Stores;
using Shiny.Hosting;
using Shiny.Locations.Infrastructure;
using Shiny.Push;
using P = Android.Manifest.Permission;

namespace Shiny.Locations;


/// <summary>
/// Android: location queries arrive as high-priority FCM data messages carrying <c>shinyLocationQueryId</c>. They are
/// claimed from Shiny.Push (<see cref="IPushMessageHandler"/>) before the app's push delegate sees them, then answered
/// with one fused location fix. FCM waits on the claim (about 19 seconds), which is why no foreground service is needed:
/// with ACCESS_BACKGROUND_LOCATION granted, the fused provider gives a background app a current fix.
/// </summary>
public class LocationPushManager(
    LocationPushConfig config,
    IServiceProvider services,
    AndroidPlatform platform,
    IPushManager push,
    IGpsManager gps,
    [FromKeyedServices(StoreKeys.Default)] IKeyValueStore store,
    ILogger<LocationPushManager> logger
) : ILocationPushManager, IPushMessageHandler, IPushDelegate, IShinyStartupTask
{
    const string TokenKey = "Shiny.Locations.Push.Token";
    static readonly HttpClient Http = new();

    readonly LocationQueryStore queries = new(
        Path.Combine(platform.AppData.FullName, LocationPushWire.DirectoryName),
        config.RecentQueryLimit
    );


    /// <inheritdoc />
    public LocationPushRegistration? CurrentRegistration
    {
        get
        {
            var token = store.Get<string>(TokenKey);
            return token == null ? null : ToRegistration(token);
        }
    }


    /// <inheritdoc />
    public Task<AccessState> RequestAccess()
        => gps.RequestAccess(new GpsRequest(GpsBackgroundMode.Standard, config.DesiredAccuracy is LocationQueryAccuracy.Best or LocationQueryAccuracy.NearestTenMeters));


    /// <inheritdoc />
    public async Task<LocationPushRegistration> Register()
    {
        var token = push.NativeRegistrationToken;
        if (token == null)
        {
            // Shiny.Push only registers FCM through RequestAccess (which asks for POST_NOTIFICATIONS on 13+)
            var result = await push.RequestAccess().ConfigureAwait(false);
            if (result.Status != AccessState.Available)
                throw new PermissionException("Location Push (push registration)", result.Status);

            token = push.NativeRegistrationToken;
        }
        if (token == null)
            throw new InvalidOperationException("Shiny.Push did not return an FCM token");

        return await this.SetToken(token).ConfigureAwait(false);
    }


    /// <inheritdoc />
    public Task Unregister()
    {
        // Shiny.Push stays registered - the app may use it for other pushes. Queries that still arrive are answered denied.
        store.Remove(TokenKey);
        return Task.CompletedTask;
    }


    /// <inheritdoc />
    public IReadOnlyList<LocationQueryRecord> GetRecentQueries()
    {
        _ = this.DrainQueue();
        return this.queries.GetRecent();
    }


    /// <inheritdoc />
    public Task UpdateReplyHeaders(IReadOnlyDictionary<string, string>? headers)
    {
        ReplyHeaderStore.Set(store, headers);
        return Task.CompletedTask;
    }


    /// <inheritdoc />
    public void Start()
    {
        // the startup task runs on the main thread - the drain may wait on the queue lock, so it runs off it
        _ = Task.Run(this.DrainQueue);
        var current = push.NativeRegistrationToken;
        if (this.CurrentRegistration != null && current != null && current != store.Get<string>(TokenKey))
            _ = this.SetToken(current);
    }


    /// <inheritdoc />
    public async Task<bool> TryHandle(PushNotification notification)
    {
        if (!LocationQueryParser.TryParse(notification.Data, config.DefaultReplyUri, out var query))
            return false;

        if (query == null)
        {
            logger.LogError("A location query push arrived without a usable id or reply URL ({Key}) and no DefaultReplyUri is configured - it cannot be answered", LocationPushWire.ReplyUriKey);
            return true;
        }

        var responder = new LocationQueryResponder(config, LocationPushPlatform.Android, this.queries, Http, logger);
        await responder
            .Respond(
                query,
                this.CurrentRegistration != null,
                services.GetServices<ILocationPushDelegate>(),
                this.HasPermission,
                this.GetFix,
                ReplyHeaderStore.Get(store, config)
            )
            .ConfigureAwait(false);

        // awaited: FCM keeps the process for the handler, so OnReplied runs inside that budget
        await this.DrainQueue().ConfigureAwait(false);
        return true;
    }


    bool HasPermission()
    {
        var foreground =
            platform.GetCurrentPermissionStatus(P.AccessFineLocation) == AccessState.Available ||
            platform.GetCurrentPermissionStatus(P.AccessCoarseLocation) == AccessState.Available;

        var background =
            !OperatingSystem.IsAndroidVersionAtLeast(29) ||
            platform.GetCurrentPermissionStatus(P.AccessBackgroundLocation) == AccessState.Available;

        return foreground && background;
    }


    async Task<LocationFix?> GetFix(CancellationToken cancelToken)
    {
        if (!this.IsLocationEnabled())
            return null;

        // the fused provider's own duration runs a little past ours, so running out of time reads as a timeout
        // (our token) and a null result before then really is "no location available"
        var request = new CurrentLocationRequest.Builder()
            .SetPriority(ToPriority(config.DesiredAccuracy))
            .SetDurationMillis((long)(config.Timeout + TimeSpan.FromSeconds(2)).TotalMilliseconds)
            .Build();

        var gmsCancel = new Android.Gms.Tasks.CancellationTokenSource();
        using var registration = cancelToken.Register(() => gmsCancel.Cancel());

        var location = await LocationServices
            .GetFusedLocationProviderClient(platform.AppContext)
            .GetCurrentLocation(request, gmsCancel.Token)
            .AsAsync<Android.Locations.Location>()
            .ConfigureAwait(false);

        cancelToken.ThrowIfCancellationRequested();
        return location == null ? null : ToFix(location);
    }


    bool IsLocationEnabled()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(28))
            return true;

        // not disposed: the system service is a per-context singleton, and Java interop hands every caller the same
        // managed peer - disposing it breaks everyone else holding it (LocationServicesGpsManager keeps one)
        var manager = platform.GetSystemService<Android.Locations.LocationManager>(Context.LocationService);
        return manager.IsLocationEnabled;
    }


    static int ToPriority(LocationQueryAccuracy accuracy) => accuracy switch
    {
        LocationQueryAccuracy.HundredMeters => 102,   // PRIORITY_BALANCED_POWER_ACCURACY
        LocationQueryAccuracy.Kilometer => 104,       // PRIORITY_LOW_POWER
        _ => 100                                      // PRIORITY_HIGH_ACCURACY
    };


    static LocationFix ToFix(Android.Locations.Location location) => new(
        location.Latitude,
        location.Longitude,
        location.HasAccuracy ? location.Accuracy : -1,
        DateTimeOffset.FromUnixTimeMilliseconds(location.Time),
        location.HasAltitude ? location.Altitude : null,
        location.HasVerticalAccuracy ? location.VerticalAccuracyMeters : null,
        location.HasSpeed ? location.Speed : null,
        location.HasBearing ? location.Bearing : null
    );


    async Task<LocationPushRegistration> SetToken(string token)
    {
        var registration = ToRegistration(token);
        if (store.Get<string>(TokenKey) != token)
        {
            store.Set(TokenKey, token);
            await services
                .RunDelegates<ILocationPushDelegate>(x => x.OnTokenChanged(registration), logger)
                .ConfigureAwait(false);
        }
        return registration;
    }


    async Task DrainQueue()
    {
        try
        {
            var drained = this.queries.Drain(LocationPushPlatform.Android);
            foreach (var record in drained)
                await services.RunDelegates<ILocationPushDelegate>(x => x.OnReplied(record), logger).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not read the location push records");
        }
    }


    static LocationPushRegistration ToRegistration(string token)
        => new(token, LocationPushPlatform.Android, LocationPushCapabilities.PushEmulated);


    // IPushDelegate - only to follow FCM token changes; Shiny.Push stores the tokens before calling these
    Task IPushDelegate.OnNewToken(string token)
    {
        var native = push.NativeRegistrationToken;
        if (this.CurrentRegistration == null || native == null)
            return Task.CompletedTask;

        return this.SetToken(native);
    }

    Task IPushDelegate.OnUnRegistered(string token)
    {
        if (this.CurrentRegistration != null)
        {
            logger.LogWarning("Shiny.Push was unregistered (UnRegister, or notifications turned off) - location push is unregistered with it");
            store.Remove(TokenKey);
        }
        return Task.CompletedTask;
    }

    Task IPushDelegate.OnEntry(PushNotification notification) => Task.CompletedTask;
    Task IPushDelegate.OnReceived(PushNotification notification) => Task.CompletedTask;
}
