using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using CoreLocation;
using Foundation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shiny.Extensions.Stores;
using Shiny.Locations.Infrastructure;

// CA1416: the location push APIs are iOS-only, and the analyzer assumes an iOS assembly may also run on Mac Catalyst.
// It can't here - this package has no Mac Catalyst build and a maccatalyst app never loads its iOS assembly.
#pragma warning disable CA1416

namespace Shiny.Locations;


/// <summary>
/// iOS: the location push service extension (ShinyLocationPush.appex, built by Shiny.Locations.Push.targets) answers
/// every query with no C# running. This side registers for location pushes, keeps the extension's configuration in
/// the app group current, and collects the records the extension leaves there.
/// </summary>
public class LocationPushManager : ShinyLifecycleTask, ILocationPushManager
{
    // the bundle Shiny.Locations.Push.targets builds, and the key it stamps into the extension's Info.plist
    const string ExtensionBundleName = "ShinyLocationPush.appex";
    const string AppGroupInfoKey = "ShinyLocationPushAppGroup";
    const string TokenKey = "Shiny.Locations.Push.Token";

    readonly LocationPushConfig config;
    readonly IServiceProvider services;
    readonly IGpsManager gps;
    readonly IPlatform platform;
    readonly IKeyValueStore store;
    readonly ILogger logger;
    readonly string? appGroup;
    readonly string? sharedDirectory;
    readonly LocationQueryStore queries;
    CLLocationManager? locationManager;


    /// <summary>Resolved by DI - see <c>AddLocationPush</c>.</summary>
    public LocationPushManager(
        LocationPushConfig config,
        IServiceProvider services,
        IGpsManager gps,
        IPlatform platform,
        [FromKeyedServices(StoreKeys.Default)] IKeyValueStore store,
        ILogger<LocationPushManager> logger
    )
    {
        this.config = config;
        this.services = services;
        this.gps = gps;
        this.platform = platform;
        this.store = store;
        this.logger = logger;

        var plugIns = NSBundle.MainBundle.BuiltinPluginsPath;
        var extension = plugIns == null ? null : NSBundle.FromPath(Path.Combine(plugIns, ExtensionBundleName));
        this.appGroup = extension?.ObjectForInfoDictionary(AppGroupInfoKey)?.ToString();

        var container = this.appGroup == null ? null : NSFileManager.DefaultManager.GetContainerUrl(this.appGroup)?.Path;
        if (container != null)
            this.sharedDirectory = Path.Combine(container, LocationPushWire.DirectoryName);

        else if (extension == null)
            logger.LogWarning("This app has no location push extension - set <ShinyLocationPushExtension>true</ShinyLocationPushExtension> and <ShinyLocationPushAppGroup> and build on a Mac.");

        else
            logger.LogWarning("The app group '{AppGroup}' has no container - the app is not entitled to it. Check the provisioning profile includes the group.", this.appGroup);

        // without the app group nothing can be shared with the extension; the log still works locally
        this.queries = new LocationQueryStore(
            this.sharedDirectory ?? Path.Combine(platform.AppData.FullName, LocationPushWire.DirectoryName),
            config.RecentQueryLimit
        );
    }


    /// <inheritdoc />
    public LocationPushRegistration? CurrentRegistration
    {
        get
        {
            var token = this.store.Get<string>(TokenKey);
            return token == null ? null : ToRegistration(token);
        }
    }


    /// <inheritdoc />
    public Task<AccessState> RequestAccess()
        => this.gps.RequestAccess(new GpsRequest(GpsBackgroundMode.Standard, this.config.DesiredAccuracy is LocationQueryAccuracy.Best or LocationQueryAccuracy.NearestTenMeters));


    /// <inheritdoc />
    public async Task<LocationPushRegistration> Register()
    {
        if (this.sharedDirectory == null)
            throw new InvalidOperationException("The location push extension or its app group is missing - set <ShinyLocationPushExtension>true</ShinyLocationPushExtension> and <ShinyLocationPushAppGroup> in the app's project file, build on a Mac, and make sure the app's provisioning profile includes the app group.");

        this.WriteConfig();
        var token = await this.StartMonitoring().ConfigureAwait(false);
        return await this.SetToken(token).ConfigureAwait(false);
    }


    /// <inheritdoc />
    public Task Unregister()
    {
        this.platform.InvokeOnMainThread(() => (this.locationManager ??= new CLLocationManager()).StopMonitoringLocationPushes());

        // no config: the extension answers any query that still arrives with denied
        var path = this.ConfigPath;
        if (path != null && File.Exists(path))
            File.Delete(path);

        this.store.Remove(TokenKey);
        return Task.CompletedTask;
    }


    /// <inheritdoc />
    public IReadOnlyList<LocationQueryRecord> GetRecentQueries()
    {
        this.DrainQueue();
        return this.queries.GetRecent();
    }


    /// <inheritdoc />
    public Task UpdateReplyHeaders(IReadOnlyDictionary<string, string>? headers)
    {
        ReplyHeaderStore.Set(this.store, headers);
        if (this.CurrentRegistration != null)
            this.WriteConfig();

        return Task.CompletedTask;
    }


    /// <inheritdoc />
    public override void Start()
    {
        base.Start();
        if (this.CurrentRegistration == null || this.sharedDirectory == null)
            return;

        // Apple: start monitoring on every launch, like registerForRemoteNotifications; the token can change
        this.TryWriteConfig();
        _ = this.Restart();
        this.DrainQueueInBackground();
    }


    /// <inheritdoc />
    protected override void OnStateChanged(bool backgrounding)
    {
        if (backgrounding)
            return;

        this.RetryWriteConfig();
        this.DrainQueueInBackground();
    }


    // A launch in the background before the first unlock (the app group's files are still protected) or a full disk
    // makes the config write fail - that must not take the startup task (and the app) down. The extension keeps
    // answering from the last config it has; the write is retried once protected data is available, and on every
    // return to the foreground until it succeeds.
    bool configWritePending;
    NSObject? protectedDataObserver;

    void TryWriteConfig()
    {
        try
        {
            this.WriteConfig();
            this.configWritePending = false;
        }
        catch (Exception ex)
        {
            this.logger.LogWarning(ex, "Could not write the location push configuration - retrying once protected data is available or the app returns to the foreground");
            this.configWritePending = true;
            this.protectedDataObserver ??= NSNotificationCenter.DefaultCenter.AddObserver(
                UIKit.UIApplication.ProtectedDataDidBecomeAvailable,
                _ => this.RetryWriteConfig()
            );
        }
    }


    void RetryWriteConfig()
    {
        if (this.configWritePending && this.CurrentRegistration != null && this.sharedDirectory != null)
            this.TryWriteConfig();
    }


    async Task Restart()
    {
        try
        {
            var token = await this.StartMonitoring().ConfigureAwait(false);
            await this.SetToken(token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            this.logger.LogWarning(ex, "Could not restart location push monitoring");
        }
    }


    async Task<LocationPushRegistration> SetToken(string token)
    {
        var registration = ToRegistration(token);
        if (this.store.Get<string>(TokenKey) != token)
        {
            this.store.Set(TokenKey, token);
            await this.services
                .RunDelegates<ILocationPushDelegate>(x => x.OnTokenChanged(registration), this.logger)
                .ConfigureAwait(false);
        }
        return registration;
    }


    Task<string> StartMonitoring()
    {
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        this.platform.InvokeOnMainThread(() =>
        {
            try
            {
                this.locationManager ??= new CLLocationManager();
                this.locationManager.StartMonitoringLocationPushes((data, error) =>
                {
                    if (error != null)
                        tcs.TrySetException(ToException(error));
                    else
                        tcs.TrySetResult(Convert.ToHexStringLower(data.ToArray()));
                });
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        return tcs.Task;
    }


    static Exception ToException(NSError error)
    {
        var domain = CLLocationPushServiceError.Unknown.GetDomain()?.ToString();
        if (error.Domain != domain)
            return new NSErrorException(error);

        var message = (CLLocationPushServiceError)(long)error.Code switch
        {
            CLLocationPushServiceError.MissingEntitlement => "The app is missing the com.apple.developer.location.push entitlement. Apple grants it on request for approved use cases - add it to Entitlements.plist once your provisioning profile carries it.",
            CLLocationPushServiceError.MissingPushExtension => "The app has no location push service extension - set <ShinyLocationPushExtension>true</ShinyLocationPushExtension> and build on a Mac.",
            CLLocationPushServiceError.MissingPushServerEnvironment => "The app is missing the aps-environment entitlement (Push Notifications capability), which location push needs.",
            CLLocationPushServiceError.UnsupportedPlatform => "Location push is not supported on this device.",
            _ => "Location push monitoring failed: " + error.LocalizedDescription
        };
        return new InvalidOperationException(message, new NSErrorException(error));
    }


    string? ConfigPath => this.sharedDirectory == null ? null : Path.Combine(this.sharedDirectory, LocationPushWire.ConfigFileName);


    void WriteConfig()
    {
        var path = this.ConfigPath;
        if (path == null)
            return;

        var headers = ReplyHeaderStore.Get(this.store, this.config);
        var json = LocationReplies.Serialize(LocationReplies.ToConfigFile(this.config, headers));
        Directory.CreateDirectory(this.sharedDirectory!);

        var temp = path + ".tmp";
        File.WriteAllText(temp, json);
        File.Move(temp, path, true);
    }


    // launch and the return to the foreground run on the main thread - waiting there on a queue lock the extension
    // holds (up to LocationQueryStore.LockTimeout) would freeze the UI
    void DrainQueueInBackground() => Task.Run(this.DrainQueue);


    void DrainQueue()
    {
        try
        {
            var drained = this.queries.Drain(LocationPushPlatform.Ios);
            foreach (var record in drained)
                _ = this.services.RunDelegates<ILocationPushDelegate>(x => x.OnReplied(record), this.logger);
        }
        catch (Exception ex)
        {
            this.logger.LogWarning(ex, "Could not read the location push records");
        }
    }


    static LocationPushRegistration ToRegistration(string token)
        => new(token, LocationPushPlatform.Ios, LocationPushCapabilities.Native);
}
