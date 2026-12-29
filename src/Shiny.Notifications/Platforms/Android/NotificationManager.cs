using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Android.Content;
using Android.OS;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shiny.Hosting;
using Shiny.Locations;
using Shiny.Extensions.Stores;
using Shiny.Extensions.Stores.Repositories;
using P = Android.Manifest.Permission;

namespace Shiny.Notifications;


public partial class NotificationManager(
    IServiceProvider services,
    AndroidPlatform platform,
    AndroidNotificationManager manager,
    IRepository repository,
    IChannelManager channelManager,
    IGeofenceManager geofenceManager,
    [FromKeyedServices(StoreKeys.Default)] IKeyValueStore settings,
    ILogger<NotificationManager> logger
) : INotificationManager,
    IShinyStartupTask,
    IAndroidLifecycle.IOnActivityOnCreate,
    IAndroidLifecycle.IOnActivityNewIntent,
    IAndroidLifecycle.IApplicationLifecycle
{
    /// <summary>
    /// Android drops an app's alarms on a force-stop and when exact alarm access is revoked, not only on reboot - so
    /// the stored schedule is armed again every time the app starts. Setting an alarm that still exists replaces it.
    /// </summary>
    public void Start() => _ = this.RunStartup();


    async Task RunStartup()
    {
        try
        {
            await this.processor.Value.ProcessPending().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to restore scheduled notifications");
        }
        await this.TryCheckAccessChanged().ConfigureAwait(false);
    }


    async Task TryCheckAccessChanged()
    {
        try
        {
            await this.processor.Value.CheckAccessChanged().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to check for notification access changes");
        }
    }


    /// <summary>
    /// The user may have blocked or allowed notifications (or a channel) in the system settings while the app was away
    /// </summary>
    public void OnForeground() => _ = this.TryCheckAccessChanged();
    public void OnBackground() { }


    readonly Lazy<AndroidNotificationProcessor> processor = new(() => services.GetRequiredService<AndroidNotificationProcessor>());

    public void AddChannel(Channel channel) => channelManager.Add(channel);
    public void RemoveChannel(string channelId) => channelManager.Remove(channelId);
    public void ClearChannels() => channelManager.Clear();
    public Channel? GetChannel(string channelId) => channelManager.Get(channelId);
    public IList<Channel> GetChannels() => channelManager.GetAll();


    public NotificationResponse? LaunchResponse { get; private set; }


    public async Task Cancel(int id)
    {
        var notification = repository.Get<AndroidNotification>(id.ToString());
        if (notification != null)
        {
            await this.CancelInternal(notification).ConfigureAwait(false);
            repository.Remove<AndroidNotification>(id.ToString());
        }
        else
        {
            // an immediate notification is never stored, but may still be showing
            manager.CancelDisplayed(id);
            manager.DeleteImage(id);
        }
    }


    public async Task Cancel(int id, CancelScope scope)
    {
        switch (scope)
        {
            case CancelScope.DisplayedOnly:
                // off the screen only - a repeating schedule carries on
                manager.CancelDisplayed(id);
                break;

            case CancelScope.Pending:
                // the schedule stops, but what is showing stays
                var notification = repository.Get<AndroidNotification>(id.ToString());
                if (notification != null)
                {
                    await this.CancelScheduled(notification).ConfigureAwait(false);
                    repository.Remove<AndroidNotification>(id.ToString());
                    manager.DeleteImage(id);
                }
                break;

            default:
                await this.Cancel(id).ConfigureAwait(false);
                break;
        }
    }


    public async Task Cancel(CancelScope scope = CancelScope.All)
    {
        if (scope == CancelScope.All || scope == CancelScope.DisplayedOnly)
        {
            manager.NativeManager.CancelAll();
            manager.ClearDeliveries();
        }
        if (scope == CancelScope.All || scope == CancelScope.Pending)
        {
            var notifications = repository.GetAll<AndroidNotification>();
            foreach (var notification in notifications)
            {
                await this.CancelInternal(notification).ConfigureAwait(false);
            }
            repository.Clear<AndroidNotification>();
        }
    }


    public Task<Notification?> GetNotification(int notificationId)
        => Task.FromResult((Notification?)repository.Get<AndroidNotification>(notificationId.ToString()));


    public Task<IList<Notification>> GetPendingNotifications()
        => Task.FromResult((IList<Notification>)repository.GetAll<AndroidNotification>().OfType<Notification>().ToList());


    public Task<IList<DeliveredNotification>> GetDeliveredNotifications()
        => Task.FromResult(manager.GetDelivered());


    public Task<AccessState> GetCurrentAccess(AccessRequestFlags flags = AccessRequestFlags.Notification)
    {
        var state = this.processor.Value.GetNotificationAccess();
        if (state != AccessState.Available)
            return Task.FromResult(state);

        if (flags.HasFlag(AccessRequestFlags.LocationAware))
        {
            var fineLocation = platform.GetCurrentPermissionStatus(P.AccessFineLocation);
            if (fineLocation != AccessState.Available)
                return Task.FromResult(AccessState.Denied);

            if (OperatingSystem.IsAndroidVersionAtLeast(29))
            {
                var bgLocation = platform.GetCurrentPermissionStatus(P.AccessBackgroundLocation);
                if (bgLocation != AccessState.Available)
                    return Task.FromResult(AccessState.Denied);
            }
        }

        if (OperatingSystem.IsAndroidVersionAtLeast(31) && flags.HasFlag(AccessRequestFlags.TimeSensitivity))
        {
            if (!manager.Alarms.CanScheduleExactAlarms())
                return Task.FromResult(AccessState.Restricted);
        }

        if (flags.HasFlag(AccessRequestFlags.FullScreenIntent) && !manager.CanUseFullScreenIntent())
            return Task.FromResult(AccessState.Restricted);

        if (flags.HasFlag(AccessRequestFlags.DoNotDisturbAccess) && !manager.SystemManager.IsNotificationPolicyAccessGranted)
            return Task.FromResult(AccessState.Restricted);

        return Task.FromResult(AccessState.Available);
    }


    public Task<NotificationAccessStatus> GetAccessStatus()
    {
        var state = this.processor.Value.GetNotificationAccess();
        var blocked = channelManager is ChannelManager cm ? cm.GetBlockedChannels() : [];

        return Task.FromResult(new NotificationAccessStatus(
            state,
            ExactAlarms: !OperatingSystem.IsAndroidVersionAtLeast(31) || manager.Alarms.CanScheduleExactAlarms(),
            FullScreenIntent: manager.CanUseFullScreenIntent(),
            DoNotDisturbAccess: manager.SystemManager.IsNotificationPolicyAccessGranted,
            BlockedChannels: blocked
        ));
    }


    public async Task<AccessState> RequestAccess(AccessRequestFlags access)
    {
        var list = new List<string>();

        if (OperatingSystem.IsAndroidVersionAtLeast(33))
            list.Add(P.PostNotifications); // required

        if (access.HasFlag(AccessRequestFlags.LocationAware))
            list.AddRange([ P.AccessCoarseLocation, P.AccessFineLocation ]); // required, along with access bg

        if (list.Count > 0)
        {
            var result = await platform.RequestPermissions(list.ToArray());
            if (list.Contains(P.PostNotifications) && !result.IsGranted(P.PostNotifications))
                return AccessState.Denied;

            if (access.HasFlag(AccessRequestFlags.LocationAware))
            {
                if (!result.IsGranted(P.AccessFineLocation))
                    return AccessState.Denied;

                if (OperatingSystem.IsAndroidVersionAtLeast(29))
                {
                    var bgResult = await platform.RequestAccess(P.AccessBackgroundLocation);
                    if (bgResult != AccessState.Available)
                        return AccessState.Denied;
                }
            }
        }

        if (!manager.NativeManager.AreNotificationsEnabled())
            return AccessState.Disabled;

        // SCHEDULE_EXACT_ALARM is a special app-op permission, not a runtime permission
        // It must be checked via AlarmManager.CanScheduleExactAlarms() and granted via Settings
        if (OperatingSystem.IsAndroidVersionAtLeast(31) && access.HasFlag(AccessRequestFlags.TimeSensitivity))
        {
            if (!manager.Alarms.CanScheduleExactAlarms())
            {
                await this.OpenSettingsAndWait(Android.Provider.Settings.ActionRequestScheduleExactAlarm, true).ConfigureAwait(false);
                if (!manager.Alarms.CanScheduleExactAlarms())
                    return AccessState.Restricted;
            }
        }

        if (access.HasFlag(AccessRequestFlags.FullScreenIntent))
        {
            if (!platform.IsInManifest("android.permission.USE_FULL_SCREEN_INTENT"))
                logger.LogWarning("AccessRequestFlags.FullScreenIntent requested, but the app does not declare USE_FULL_SCREEN_INTENT in its manifest - Shiny does not add it");

            if (OperatingSystem.IsAndroidVersionAtLeast(34) && !manager.CanUseFullScreenIntent())
            {
                await this.OpenSettingsAndWait(Android.Provider.Settings.ActionManageAppUseFullScreenIntent, true).ConfigureAwait(false);
                if (!manager.CanUseFullScreenIntent())
                    return AccessState.Restricted;
            }
        }

        if (access.HasFlag(AccessRequestFlags.DoNotDisturbAccess))
        {
            if (!platform.IsInManifest(P.AccessNotificationPolicy))
                logger.LogWarning("AccessRequestFlags.DoNotDisturbAccess requested, but the app does not declare ACCESS_NOTIFICATION_POLICY in its manifest - Shiny does not add it");

            if (!manager.SystemManager.IsNotificationPolicyAccessGranted)
            {
                // the policy access screen lists every app - it takes no package uri
                await this.OpenSettingsAndWait(Android.Provider.Settings.ActionNotificationPolicyAccessSettings, false).ConfigureAwait(false);
                if (!manager.SystemManager.IsNotificationPolicyAccessGranted)
                    return AccessState.Restricted;
            }
        }

        return AccessState.Available;
    }


    async Task OpenSettingsAndWait(string action, bool packageUri)
    {
        var intent = packageUri
            ? new Intent(action, Android.Net.Uri.Parse("package:" + platform.AppContext.PackageName))
            : new Intent(action);

        intent.AddFlags(ActivityFlags.NewTask);
        platform.AppContext.StartActivity(intent);

        // wait for the user to return from settings
        await platform.WaitForActivity(ActivityState.Resumed).ConfigureAwait(false);
    }


    public Task<bool> OpenSettings(string? channelId = null)
    {
        try
        {
            var context = platform.AppContext;
            Intent intent;
            if (channelId.IsEmpty())
            {
                intent = new Intent(Android.Provider.Settings.ActionAppNotificationSettings);
            }
            else
            {
                var nativeId = channelManager is ChannelManager cm ? cm.GetNativeId(channelId!) : channelId!;
                intent = new Intent(Android.Provider.Settings.ActionChannelNotificationSettings);
                intent.PutExtra(Android.Provider.Settings.ExtraChannelId, nativeId);
            }
            intent.PutExtra(Android.Provider.Settings.ExtraAppPackage, context.PackageName);
            intent.AddFlags(ActivityFlags.NewTask);
            context.StartActivity(intent);
            return Task.FromResult(true);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not open the notification settings");
            return Task.FromResult(false);
        }
    }


    public async Task Send(Notification notification)
    {
        notification.AssertValid();

        if (notification.Id == 0)
        {
            notification.Id = settings.IncrementValue("NotificationId");
        }
        else
        {
            // sending an id again replaces it (as iOS and Windows do) - the earlier schedule, alarm or geofence must
            // not still fire later
            var existing = repository.Get<AndroidNotification>(notification.Id.ToString());
            if (existing != null)
            {
                await this.CancelScheduled(existing).ConfigureAwait(false);
                repository.Remove<AndroidNotification>(existing.Id.ToString());
            }
        }

        // convert AFTER the id is assigned - TryToNative copies the source notification when it
        // isn't already an AndroidNotification, so converting earlier would leave android.Id == 0.
        // From here on everything operates on `android` so the persisted entity, the alarm, and
        // the reads (GetPendingNotifications/Get/Remove/Clear all use AndroidNotification) agree.
        var android = notification.TryToNative<AndroidNotification>();

        var channelId = android.Channel ?? Channel.Default.Identifier;
        var channel = channelManager.Get(channelId);
        if (channel == null)
            throw new InvalidProgramException("No channel found for " + channelId);

        if (android.RepeatInterval != null)
        {
            // the trigger anchors the first occurrence itself (StartAt) - none left means nothing to schedule
            var next = android.RepeatInterval.GetNextOccurrence();
            if (next == null)
            {
                logger.LogWarning("Repeating notification {NotificationId} has no occurrence before its EndAt - nothing is scheduled", android.Id);
                return;
            }
            android.ScheduleDate = next;
        }

        await manager.StoreImage(android).ConfigureAwait(false);

        if (android is { ScheduleDate: null, Geofence: null })
        {
            await this.processor.Value.Present(android, channel).ConfigureAwait(false);

            // the bitmap now lives in the posted notification
            manager.DeleteImage(android.Id);
        }
        else
        {
            // built once now, so a bad icon or color fails the send rather than the alarm
            manager.CreateNativeBuilder(android, channel);

            // ensure a channel is set
            android.Channel = channel.Identifier;

            if (android.Geofence != null)
            {
                await geofenceManager.StartMonitoring(new GeofenceRegion(
                    AndroidNotificationProcessor.GetGeofenceId(android),
                    android.Geofence.Center!,
                    android.Geofence.Radius!,
                    false,
                    android.Geofence.NotifyOnEntry,
                    android.Geofence.NotifyOnExit
                ));
                repository.Set(android);
            }
            else
            {
                repository.Set(android);
                manager.SetAlarm(android);
            }
        }
    }


    protected virtual async Task CancelInternal(Notification notification)
    {
        await this.CancelScheduled(notification).ConfigureAwait(false);
        manager.CancelDisplayed(notification.Id);
        manager.DeleteImage(notification.Id);
    }


    async Task CancelScheduled(Notification notification)
    {
        if (notification.Geofence != null)
        {
            var geofenceId = AndroidNotificationProcessor.GetGeofenceId(notification);
            await geofenceManager.StopMonitoring(geofenceId).ConfigureAwait(false);
        }
        if (notification.ScheduleDate != null || notification.RepeatInterval != null)
            manager.CancelAlarm(notification);
    }


    public void Handle(Android.App.Activity activity, Intent intent) => _ = this.HandleIntent(intent, false);


    async Task HandleIntent(Intent? intent, bool launch)
    {
        try
        {
            await this.processor.Value
                .ProcessIntent(intent, launch ? this.SetLaunchResponse : null)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error trying to process intent");
        }
    }


    void SetLaunchResponse(NotificationResponse response) => this.LaunchResponse ??= response;


    bool firstActivitySeen;
    public void ActivityOnCreate(Android.App.Activity activity, Bundle? savedInstanceState)
    {
        // only the first activity of the process can have been started by the tap that started the process
        var first = !this.firstActivitySeen;
        this.firstActivitySeen = true;

        // a recreated activity (rotation, process restore) or one reopened from recents still carries the intent
        // that launched it - processing it again would run OnEntry a second time for the same tap
        if (savedInstanceState == null && !activity.IsLaunchedFromHistory())
            _ = this.HandleIntent(activity.Intent, first);
    }


    #region Android extensions

    internal void AddChannelGroup(AndroidChannelGroup group) => this.AndroidChannels.AddGroup(group);
    internal void RemoveChannelGroup(string groupId) => this.AndroidChannels.RemoveGroup(groupId);
    internal IList<AndroidChannelGroup> GetChannelGroups() => this.AndroidChannels.GetGroups();

    ChannelManager AndroidChannels => channelManager as ChannelManager
        ?? throw new InvalidOperationException("Channel groups need Shiny's Android ChannelManager");


    internal Task UpdateProgress(int id, int current, int? max)
    {
        var delivery = manager.GetDelivery(id);
        var pending = repository.Get<AndroidNotification>(id.ToString());
        var stored = delivery?.Notification ?? pending;

        var resolvedMax = max ?? stored?.Progress?.Max ?? 100;
        var progress = new AndroidProgress(resolvedMax, Math.Clamp(current, 0, resolvedMax), false);

        var reposted = manager.TryUpdateDisplayedProgress(id, progress);
        if (!reposted && delivery != null && pending == null)
        {
            // it left the screen (dismissed) - nothing to update
            manager.RemoveDelivery(id);
            logger.LogDebug("Notification {NotificationId} is no longer showing - progress not updated", id);
            return Task.CompletedTask;
        }
        if (!reposted && stored == null)
        {
            logger.LogWarning("Notification {NotificationId} is neither showing nor pending - progress not updated", id);
            return Task.CompletedTask;
        }

        if (delivery != null)
        {
            delivery.Value.Notification.Progress = progress;
            delivery.Value.Notification.OnlyAlertOnce = true;
            manager.StoreDelivery(delivery.Value.Notification, true);
        }
        if (pending != null)
        {
            // a scheduled one shows the latest progress when it fires
            pending.Progress = progress;
            repository.Set(pending);
        }
        return Task.CompletedTask;
    }


    internal async Task StartForeground(AndroidNotification notification, Android.Content.PM.ForegroundService serviceType)
    {
        if (notification.Id == 0)
            notification.Id = settings.IncrementValue("NotificationId");

        var channel = manager.ResolveChannel(notification);
        await manager.StoreImage(notification).ConfigureAwait(false);

        notification.OnGoing = true;
        var builder = manager.CreateNativeBuilder(notification, channel);
        builder.SetForegroundServiceBehavior(AndroidX.Core.App.NotificationCompat.ForegroundServiceImmediate);
        var native = builder.Build()!;

        var serializer = services.GetRequiredService<ISerializer>();
        await ShinyNotificationForegroundService
            .Start(platform, notification.Id, serializer.Serialize(notification), native, serviceType)
            .ConfigureAwait(false);

        manager.StoreDelivery(notification);
        manager.DeleteImage(notification.Id);
    }


    internal void StopForeground(bool removeNotification)
    {
        var id = ShinyNotificationForegroundService.CurrentNotificationId;
        ShinyNotificationForegroundService.Stop(platform, removeNotification);
        if (removeNotification && id != null)
            manager.RemoveDelivery(id.Value);
    }

    #endregion
}
