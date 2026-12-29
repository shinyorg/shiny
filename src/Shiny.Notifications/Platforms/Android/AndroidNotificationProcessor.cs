using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shiny.Hosting;
using Shiny.Locations;
using Shiny.Extensions.Stores;
using Shiny.Extensions.Stores.Repositories;
using P = Android.Manifest.Permission;

namespace Shiny.Notifications;


public class AndroidNotificationProcessor
{
    public const string IntentNotificationKey = "ShinyNotification";
    public const string IntentActionKey = "Action";
    public const string RemoteInputResultKey = "Result";

    /// <summary>
    /// The int extra carrying the notification id on a dismiss broadcast
    /// </summary>
    public const string IntentNotificationIdKey = "ShinyNotificationId";

    /// <summary>
    /// The int extra carrying the notification id on the activity a full-screen intent
    /// (<see cref="AndroidNotification.FullScreenIntent"/>) starts
    /// </summary>
    public const string IntentFullScreenNotificationIdKey = "ShinyFullScreenNotificationId";

    /// <summary>
    /// The default key/value store key holding the last access state seen (OnAccessChanged)
    /// </summary>
    public const string LastAccessStateKey = "Shiny.Notifications.LastAccessState";
    const string LastBlockedChannelsKey = "Shiny.Notifications.LastBlockedChannels";

    readonly AndroidNotificationManager notificationManager;
    readonly IGeofenceManager geofenceManager;
    readonly IRepository repository;
    readonly ISerializer serializer;
    readonly ILogger logger;
    readonly IEnumerable<INotificationDelegate> delegates;
    readonly Lazy<AndroidPlatform> platform;
    readonly Lazy<IKeyValueStore> settings;
    readonly Lazy<IChannelManager> channelManager;
    readonly object accessLock = new();

    // startup, the boot/exact-alarm receivers, alarms and geofences can all run at once - one at a time, so a due
    // notification is delivered (and OnReceived raised) once
    readonly System.Threading.SemaphoreSlim deliveryLock = new(1, 1);

    // an alarm may fire a little ahead of its schedule date - anything later than this is a schedule startup moved on
    static readonly TimeSpan AlarmTolerance = TimeSpan.FromMinutes(1);


    public AndroidNotificationProcessor(
        AndroidNotificationManager notificationManager,
        IGeofenceManager geofenceManager,
        IRepository repository,
        ISerializer serializer,
        ILogger<AndroidNotificationProcessor> logger,
        IEnumerable<INotificationDelegate> delegates
    )
    {
        this.notificationManager = notificationManager;
        this.geofenceManager = geofenceManager;
        this.repository = repository;
        this.serializer = serializer;
        this.logger = logger;
        this.delegates = delegates;
        this.platform = new(() => Host.ServiceProvider.GetRequiredService<AndroidPlatform>());
        this.settings = new(() => Host.ServiceProvider.GetRequiredKeyedService<IKeyValueStore>(StoreKeys.Default));
        this.channelManager = new(() => Host.ServiceProvider.GetRequiredService<IChannelManager>());
    }


    public AndroidNotificationProcessor(
        AndroidNotificationManager notificationManager,
        IGeofenceManager geofenceManager,
        IRepository repository,
        ISerializer serializer,
        AndroidPlatform platform,
        IChannelManager channelManager,
        [FromKeyedServices(StoreKeys.Default)] IKeyValueStore settings,
        ILogger<AndroidNotificationProcessor> logger,
        IEnumerable<INotificationDelegate> delegates
    )
    {
        this.notificationManager = notificationManager;
        this.geofenceManager = geofenceManager;
        this.repository = repository;
        this.serializer = serializer;
        this.logger = logger;
        this.delegates = delegates;
        this.platform = new(platform);
        this.settings = new(settings);
        this.channelManager = new(channelManager);
    }


    public static string GetGeofenceId(Notification notification) => GeofenceKey + notification.Id.ToString();
    const string GeofenceKey = "NOTIFICATION:";


    public Task TryProcessIntent(Intent? intent) => this.ProcessIntent(intent, null);


    /// <summary>
    /// Reads the notification tap (or action) an intent carries - null when it carries none
    /// </summary>
    internal NotificationResponse? ParseIntent(Intent? intent)
    {
        if (intent == null || !intent.HasExtra(IntentNotificationKey))
            return null;

        // an alarm intent carries the id as an int under the same key - only the string form is a notification
        var notificationString = intent.GetStringExtra(IntentNotificationKey);
        if (notificationString.IsEmpty())
            return null;

        try
        {
            var notification = this.serializer.Deserialize<Notification>(notificationString!);
            if (notification == null)
                return null;

            var action = intent.GetStringExtra(IntentActionKey);
            var text = RemoteInput.GetResultsFromIntent(intent)?.GetString(RemoteInputResultKey);
            return new NotificationResponse(notification, action, text);
        }
        catch (Exception ex)
        {
            this.logger.LogWarning(ex, "Could not read the notification from the intent");
            return null;
        }
    }


    /// <summary>
    /// Runs OnEntry for the tap an intent carries. <paramref name="onParsed"/> sees the response first (LaunchResponse).
    /// </summary>
    internal async Task ProcessIntent(Intent? intent, Action<NotificationResponse>? onParsed)
    {
        var response = this.ParseIntent(intent);
        if (response == null)
            return;

        onParsed?.Invoke(response);
        if (!this.delegates.Any())
            return;

        var notification = response.Notification;
        var text = response.Text;

        // the notification lives within the intent since it has already been removed from the repo
        await this.delegates
            .RunDelegates(
                x => x.OnEntry(response),
                this.logger
            )
            .ConfigureAwait(false);

        // a reply to a conversation joins its history (Android shows a spinner until the notification is updated);
        // anything else is done with once the delegates have seen it
        var appended =
            !text.IsEmpty() &&
            notification.Sender != null &&
            this.notificationManager.Configuration.AppendRepliesToConversation &&
            this.notificationManager.TryAppendReply(notification.Id, text!);

        if (!appended)
            this.notificationManager.CancelDisplayed(notification.Id);
    }


    /// <summary>
    /// The user swiped a notification away (or cleared all): raises OnDismissed with the whole notification Shiny
    /// delivered, forgets the delivery and brings the group summary up to date
    /// </summary>
    public async Task ProcessDismiss(Intent intent)
    {
        var id = intent.GetIntExtra(IntentNotificationIdKey, 0);
        if (id == 0)
            return;

        var delivery = this.notificationManager.GetDelivery(id);
        Notification? notification = delivery?.Notification ?? this.repository.Get<AndroidNotification>(id.ToString());
        notification ??= this.ParseIntent(intent)?.Notification;

        this.notificationManager.RemoveDelivery(id);
        if (!notification?.Thread.IsEmpty() ?? false)
            this.notificationManager.RefreshGroup(notification!.Thread!, id);

        if (notification == null)
            return;

        // Android also sends the delete intent when ExpiresAfter (SetTimeoutAfter) removes it - that is not the user.
        // The timeout counts from the same base the builder uses: the schedule date, else when it was shown
        var expiryBase = notification.ScheduleDate ?? delivery?.DeliveredAt;
        if (notification.ExpiresAfter != null && expiryBase != null && expiryBase.Value + notification.ExpiresAfter.Value <= DateTimeOffset.UtcNow.AddSeconds(2))
        {
            this.logger.LogDebug("Notification {NotificationId} timed out (ExpiresAfter) - not a dismissal", id);
            return;
        }

        await this.delegates
            .RunDelegates(x => x.OnDismissed(notification), this.logger)
            .ConfigureAwait(false);
    }


    /// <summary>
    /// Shows a notification as the delegates' OnPresenting decides, then runs OnReceived (also when it was hidden).
    /// Returns true when it was posted.
    /// </summary>
    public async Task<bool> Present(AndroidNotification notification, Channel? channel = null)
    {
        channel ??= this.notificationManager.ResolveChannel(notification);

        if (notification.ExpiresAfter != null)
        {
            var shownAt = notification.ScheduleDate ?? DateTimeOffset.UtcNow;
            if (shownAt + notification.ExpiresAfter.Value <= DateTimeOffset.UtcNow)
            {
                this.logger.LogInformation("Notification {NotificationId} expired (ExpiresAfter) before it could be shown - skipped", notification.Id);
                return false;
            }
        }

        var proposed = notification.GetProposedPresentation(NotificationPresentation.Default);
        var presentation = await this.delegates
            .ResolvePresentation(notification, proposed, this.logger)
            .ConfigureAwait(false);

        var shown = false;
        // Android has no banner-only notification - without the list it isn't posted at all
        if (presentation.HasFlag(NotificationPresentation.List))
        {
            var builder = this.notificationManager.CreateNativeBuilder(notification, channel, presentation);
            this.notificationManager.Notify(notification, builder.Build()!);
            shown = true;
        }
        else
        {
            this.logger.LogDebug("Notification {NotificationId} hidden by OnPresenting", notification.Id);
        }

        await this.delegates
            .RunDelegates(x => x.OnReceived(notification), this.logger)
            .ConfigureAwait(false);

        return shown;
    }


    /// <summary>
    /// Runs after a reboot, at app start and when exact alarm access is granted - Android clears an app's AlarmManager
    /// alarms on reboot, force-stop and when exact alarm access is revoked: shows the scheduled notifications that came
    /// due meanwhile and sets the alarm again for the ones still in the future. Expired geofence triggers are removed.
    /// </summary>
    public async Task ProcessPending()
    {
        await this.deliveryLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await this.ProcessPendingLocked().ConfigureAwait(false);
        }
        finally
        {
            this.deliveryLock.Release();
        }
    }


    async Task ProcessPendingLocked()
    {
        var now = DateTimeOffset.UtcNow;
        var all = this.repository
            .GetAll<AndroidNotification>()
            .ToList();

        var expired = all
            .Where(x => x.Geofence?.IsExpired(now) ?? false)
            .ToList();

        foreach (var notification in expired)
            await this.RemoveExpiredGeofence(notification).ConfigureAwait(false);

        var scheduled = all
            .Where(x => x.ScheduleDate != null)
            .ToList();

        foreach (var notification in scheduled)
        {
            try
            {
                if (notification.ScheduleDate < now)
                    await this.DeliverDue(notification).ConfigureAwait(false);
                else
                    this.notificationManager.SetAlarm(notification);
            }
            catch (Exception ex)
            {
                this.logger.LogError(ex, "Failed to restore scheduled notification {NotificationId}", notification.Id);
            }
        }
    }


    async Task RemoveExpiredGeofence(AndroidNotification notification)
    {
        try
        {
            this.logger.LogInformation("Geofence notification {NotificationId} expired - removing it", notification.Id);
            this.repository.Remove<AndroidNotification>(notification.Identifier);
            this.notificationManager.DeleteImage(notification.Id);
            await this.geofenceManager
                .StopMonitoring(GetGeofenceId(notification))
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            this.logger.LogWarning(ex, "Failed to remove expired geofence notification {NotificationId}", notification.Id);
        }
    }


    public async Task ProcessGeofence(GeofenceState newStatus, GeofenceRegion region)
    {
        if (!region.Identifier.StartsWith(GeofenceKey))
            return;

        await this.deliveryLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await this.ProcessGeofenceLocked(newStatus, region).ConfigureAwait(false);
        }
        finally
        {
            this.deliveryLock.Release();
        }
    }


    async Task ProcessGeofenceLocked(GeofenceState newStatus, GeofenceRegion region)
    {
        var notificationId = region.Identifier.Replace(GeofenceKey, String.Empty);
        var notification = this.repository.Get<AndroidNotification>(notificationId);
        if (notification?.Geofence == null)
            return;

        if (notification.Geofence.IsExpired(DateTimeOffset.UtcNow))
        {
            await this.RemoveExpiredGeofence(notification).ConfigureAwait(false);
            return;
        }

        var fire =
            (newStatus == GeofenceState.Entered && notification.Geofence.NotifyOnEntry) ||
            (newStatus == GeofenceState.Exited && notification.Geofence.NotifyOnExit);

        if (!fire)
            return;

        await this.Present(notification).ConfigureAwait(false);

        if (!notification.Geofence.Repeat)
        {
            this.repository.Remove<AndroidNotification>(notificationId);
            this.notificationManager.DeleteImage(notification.Id);
            await this.geofenceManager
                .StopMonitoring(region.Identifier)
                .ConfigureAwait(false);
        }
    }


    public async Task ProcessAlarm(Intent intent)
    {
        // get notification for alarm
        // 0 is the only id that is never stored (Send assigns one) - negative ids are valid
        var id = intent.GetIntExtra(IntentNotificationKey, 0);
        if (id == 0)
            return;

        await this.deliveryLock.WaitAsync().ConfigureAwait(false);
        try
        {
            // read inside the lock - startup may have delivered it (and moved a repeat on) meanwhile
            var notification = this.repository.Get<AndroidNotification>(id.ToString());
            var due = notification?.ScheduleDate != null && notification.ScheduleDate.Value <= DateTimeOffset.UtcNow + AlarmTolerance;

            if (due)
                await this.DeliverDue(notification!).ConfigureAwait(false);
            else if (notification != null)
                this.logger.LogDebug("Alarm for notification {NotificationId} fired, but it is not due until {ScheduleDate} - already delivered", id, notification.ScheduleDate);
        }
        finally
        {
            this.deliveryLock.Release();
        }
    }


    /// <summary>
    /// Shows a scheduled notification whose time has come - unless it is later than its MaxDeliveryDelay allows - then
    /// removes it or schedules its next occurrence
    /// </summary>
    async Task DeliverDue(AndroidNotification notification)
    {
        var now = DateTimeOffset.UtcNow;
        var late = notification.MaxDeliveryDelay != null &&
                   notification.ScheduleDate != null &&
                   now > notification.ScheduleDate.Value + notification.MaxDeliveryDelay.Value;

        if (late)
        {
            this.logger.LogWarning(
                "Notification {NotificationId} was due at {ScheduleDate} - later than its MaxDeliveryDelay of {MaxDelay}, so it is dropped",
                notification.Id,
                notification.ScheduleDate,
                notification.MaxDeliveryDelay
            );
        }
        else
        {
            try
            {
                await this.Present(notification).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // the schedule must move on, or a notification that can't be built would never leave pending
                this.logger.LogError(ex, "Failed to show scheduled notification {NotificationId}", notification.Id);
            }
        }
        this.DeleteOrReschedule(notification);
    }


    // param MUST be typed AndroidNotification, not Notification - repository.Set<T> buckets by the
    // compile-time T, so a base Notification reference would persist the reschedule into the wrong
    // type bucket and it would vanish from GetPendingNotifications/Cancel (which read AndroidNotification).
    void DeleteOrReschedule(AndroidNotification notification)
    {
        var next = notification.RepeatInterval?.GetNextOccurrence();
        if (next == null)
        {
            if (notification.RepeatInterval != null)
                this.logger.LogInformation("Repeating notification {NotificationId} has no occurrence left - removing it", notification.Id);

            this.repository.Remove<AndroidNotification>(notification.Id.ToString());
            this.notificationManager.DeleteImage(notification.Id);
        }
        else
        {
            // if repeating, set next time
            notification.ScheduleDate = next;
            this.repository.Set(notification);

            this.notificationManager.SetAlarm(notification);
        }
    }


    /// <summary>
    /// The notification access of the app, without the extras GetCurrentAccess can add
    /// </summary>
    internal AccessState GetNotificationAccess()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            var status = this.platform.Value.GetCurrentPermissionStatus(P.PostNotifications);
            if (status != AccessState.Available)
                return status;
        }

        return this.notificationManager.NativeManager.AreNotificationsEnabled()
            ? AccessState.Available
            : AccessState.Disabled;
    }


    /// <summary>
    /// Compares the access state (and the channels the user turned off) with the last seen and raises OnAccessChanged
    /// when it differs. The first observation only records it.
    /// </summary>
    public async Task CheckAccessChanged()
    {
        AccessState state;
        bool changed;
        lock (this.accessLock)
        {
            state = this.GetNotificationAccess();
            var blocked = this.channelManager.Value is ChannelManager cm
                ? String.Join(",", cm.GetBlockedChannels().Order(StringComparer.Ordinal))
                : String.Empty;

            var store = this.settings.Value;
            var lastState = store.Get<string>(LastAccessStateKey);
            var lastBlocked = store.Get<string>(LastBlockedChannelsKey) ?? String.Empty;

            store.Set(LastAccessStateKey, state.ToString());
            store.Set(LastBlockedChannelsKey, blocked);

            changed = lastState != null && (lastState != state.ToString() || lastBlocked != blocked);
        }

        if (changed)
        {
            this.logger.LogInformation("Notification access changed - now {State}", state);
            await this.delegates
                .RunDelegates(x => x.OnAccessChanged(state), this.logger)
                .ConfigureAwait(false);
        }
    }
}
