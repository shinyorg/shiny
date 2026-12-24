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
) : INotificationManager, IShinyStartupTask, IAndroidLifecycle.IOnActivityOnCreate, IAndroidLifecycle.IOnActivityNewIntent
{
    /// <summary>
    /// Android drops an app's alarms on a force-stop and when exact alarm access is revoked, not only on reboot - so
    /// the stored schedule is armed again every time the app starts. Setting an alarm that still exists replaces it.
    /// </summary>
    public void Start()
    {
        try
        {
            this.processor.Value.ProcessPending();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to restore scheduled notifications");
        }
    }


    readonly Lazy<AndroidNotificationProcessor> processor = new(() => services.GetRequiredService<AndroidNotificationProcessor>());

    public void AddChannel(Channel channel) => channelManager.Add(channel);
    public void RemoveChannel(string channelId) => channelManager.Remove(channelId);
    public void ClearChannels() => channelManager.Clear();
    public Channel? GetChannel(string channelId) => channelManager.Get(channelId);
    public IList<Channel> GetChannels() => channelManager.GetAll();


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


    public async Task Cancel(CancelScope scope = CancelScope.All)
    {
        if (scope == CancelScope.All || scope == CancelScope.DisplayedOnly)
        {
            manager.NativeManager.CancelAll();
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


    public Task<AccessState> GetCurrentAccess(AccessRequestFlags flags = AccessRequestFlags.Notification)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            var status = platform.GetCurrentPermissionStatus(P.PostNotifications);
            if (status != AccessState.Available)
                return Task.FromResult(status);
        }

        if (!manager.NativeManager.AreNotificationsEnabled())
            return Task.FromResult(AccessState.Disabled);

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

        return Task.FromResult(AccessState.Available);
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
                var intent = new Intent(
                    Android.Provider.Settings.ActionRequestScheduleExactAlarm,
                    Android.Net.Uri.Parse("package:" + platform.AppContext.PackageName)
                );
                intent.AddFlags(Android.Content.ActivityFlags.NewTask);
                platform.AppContext.StartActivity(intent);

                // wait for the user to return from settings
                await platform.WaitForActivity(ActivityState.Resumed).ConfigureAwait(false);

                if (!manager.Alarms.CanScheduleExactAlarms())
                    return AccessState.Restricted;
            }
        }

        return AccessState.Available;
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

        await manager.StoreImage(android).ConfigureAwait(false);
        var builder = manager.CreateNativeBuilder(android, channel!);

        if (android.Geofence != null)
        {
            await geofenceManager.StartMonitoring(new GeofenceRegion(
                AndroidNotificationProcessor.GetGeofenceId(android),
                android.Geofence!.Center!,
                android.Geofence!.Radius!
            ));
        }
        else if (android.RepeatInterval != null)
        {
            // calc first date if repeating interval
            android.ScheduleDate = android.RepeatInterval!.CalculateNextAlarm();
        }

        if (android is { ScheduleDate: null, Geofence: null })
        {
            var native = builder.Build()!;
            manager.Notify(android, native);

            // the bitmap now lives in the posted notification
            manager.DeleteImage(android.Id);
        }
        else
        {
            // ensure a channel is set
            android.Channel = channel!.Identifier;
            repository.Set(android);

            if (android.ScheduleDate != null)
                manager.SetAlarm(android);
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


    public async void Handle(Android.App.Activity activity, Intent intent)
    {
        try
        {
            await this.processor.Value
                .TryProcessIntent(intent)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error trying to process intent");
        }
    }

    public void ActivityOnCreate(Android.App.Activity activity, Bundle? savedInstanceState)
    {
        // a recreated activity (rotation, process restore) or one reopened from recents still carries the intent
        // that launched it - processing it again would run OnEntry a second time for the same tap
        if (savedInstanceState == null && !activity.IsLaunchedFromHistory())
            this.Handle(activity, activity.Intent!);
    }
}
