using System;
using System.Threading.Tasks;
using CoreLocation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shiny.Extensions.Stores;
using Shiny.Locations.Infrastructure;

namespace Shiny.Locations;


/// <summary>
/// Visit monitoring over CoreLocation's <c>startMonitoringVisits</c> (iOS, Mac Catalyst, macOS).
/// </summary>
/// <remarks>
/// iOS relaunches a terminated app in the background to deliver a visit. Shiny builds its startup tasks on every
/// launch, so this manager - and the <see cref="CLLocationManager"/> whose delegate receives the visit - exists
/// before CoreLocation hands it over, the same way significant location changes reach CLLocationGpsManager.
/// </remarks>
public class VisitManager : IVisitManager, IShinyStartupTask
{
    const string IsStartedKey = "Shiny.Locations.VisitManager.IsStarted";

    readonly IPlatform platform;
    readonly IServiceProvider services;
    readonly IKeyValueStore store;
    readonly ILogger logger;
    readonly CLLocationManager locationManager;


    public VisitManager(
        IPlatform platform,
        IServiceProvider services,
        [FromKeyedServices(StoreKeys.Default)] IKeyValueStore store,
        ILogger<IVisitManager> logger
    )
    {
        this.platform = platform;
        this.services = services;
        this.store = store;
        this.logger = logger;
        this.isStarted = store.Get<bool>(IsStartedKey);
        this.locationManager = new CLLocationManager
        {
            Delegate = new VisitManagerDelegate(this)
        };
    }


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


    public Task<AccessState> RequestAccess()
        => this.platform.InvokeTaskOnMainThread(() => this.locationManager.RequestAccess(true));


    public Task Start()
    {
        if (this.IsStarted)
            return Task.CompletedTask;

        var access = this.locationManager.GetCurrentStatus(true);
        if (access != AccessState.Available)
            throw new InvalidOperationException($"Visit monitoring needs 'always' location access - current access is {access}");

        this.platform.InvokeOnMainThread(this.locationManager.StartMonitoringVisits);
        this.IsStarted = true;
        return Task.CompletedTask;
    }


    public Task Stop()
    {
        if (this.IsStarted)
        {
            this.platform.InvokeOnMainThread(this.locationManager.StopMonitoringVisits);
            this.IsStarted = false;
        }
        return Task.CompletedTask;
    }


    // IShinyStartupTask - visit monitoring survives termination on its own; starting it again on every launch
    // just makes sure this manager's delegate is the one attached, and costs nothing when it already runs
    void IShinyStartupTask.Start()
    {
        if (!this.IsStarted)
            return;

        try
        {
            var access = this.locationManager.GetCurrentStatus(true);
            if (access == AccessState.Available)
                this.locationManager.StartMonitoringVisits();
            else
                this.logger.LogInformation("Visit monitoring is on but 'always' location access is now {Access}", access);
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Failed to restart visit monitoring");
        }
    }


    internal async void OnVisit(CLVisit visit)
    {
        // async void from a native callback - nothing may escape or it takes the process down
        try
        {
            var result = new LocationVisit(
                visit.Coordinate.FromNative(),
                visit.HorizontalAccuracy,
                VisitTimestamps.FromSecondsSince1970(visit.ArrivalDate.SecondsSince1970),
                VisitTimestamps.FromSecondsSince1970(visit.DepartureDate.SecondsSince1970)
            );

            await this.services
                .RunDelegates<IVisitDelegate>(x => x.OnVisit(result), this.logger)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Error processing visit");
        }
    }
}


class VisitManagerDelegate(VisitManager visitManager) : ShinyLocationDelegate
{
    public override void DidVisit(CLLocationManager manager, CLVisit visit)
        => visitManager.OnVisit(visit);
}
