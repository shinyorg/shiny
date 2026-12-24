using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Microsoft.Extensions.Logging;
using Shiny.Locations;
using Shiny.Extensions.Stores;
using Shiny.Extensions.Stores.Repositories;

namespace Shiny.Notifications;


public class AndroidNotificationProcessor
{
    public const string IntentNotificationKey = "ShinyNotification";
    public const string IntentActionKey = "Action";
    public const string RemoteInputResultKey = "Result";

    readonly AndroidNotificationManager notificationManager;
    readonly IGeofenceManager geofenceManager;
    readonly IRepository repository;
    readonly ISerializer serializer;
    readonly ILogger logger;
    readonly IEnumerable<INotificationDelegate> delegates;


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
    }


    public static string GetGeofenceId(Notification notification) => GeofenceKey + notification.Id.ToString();
    const string GeofenceKey = "NOTIFICATION:";


    public async Task TryProcessIntent(Intent? intent)
    {
        if (intent == null || !this.delegates.Any())
            return;

        if (intent.HasExtra(IntentNotificationKey))
        {
            var notificationString = intent.GetStringExtra(IntentNotificationKey);
            var notification = this.serializer.Deserialize<Notification>(notificationString);

            var action = intent.GetStringExtra(IntentActionKey);
            var text = RemoteInput.GetResultsFromIntent(intent)?.GetString("Result");
            var response = new NotificationResponse(notification, action, text);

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
    }


    /// <summary>
    /// Runs after a reboot, at app start and when exact alarm access is granted - Android clears an app's AlarmManager
    /// alarms on reboot, force-stop and when exact alarm access is revoked: shows the scheduled notifications that came
    /// due meanwhile and sets the alarm again for the ones still in the future.
    /// </summary>
    public void ProcessPending()
    {
        var now = DateTimeOffset.UtcNow;
        var scheduled = this.repository
            .GetAll<AndroidNotification>()
            .Where(x => x.ScheduleDate != null)
            .ToList();

        foreach (var notification in scheduled)
        {
            try
            {
                if (notification.ScheduleDate < now)
                {
                    this.notificationManager.Send(notification);
                    this.DeleteOrReschedule(notification);
                }
                else
                {
                    this.notificationManager.SetAlarm(notification);
                }
            }
            catch (Exception ex)
            {
                this.logger.LogError(ex, "Failed to restore scheduled notification {NotificationId}", notification.Id);
            }
        }
    }


    public async Task ProcessGeofence(GeofenceState newStatus, GeofenceRegion region)
    {
        // this is to match iOS behaviour
        if (newStatus != GeofenceState.Entered || !region.Identifier.StartsWith(GeofenceKey))
            return;

        var notificationId = region.Identifier.Replace(GeofenceKey, String.Empty);
        var notification = this.repository.Get<AndroidNotification>(notificationId);

        if (notification?.Geofence != null)
        {
            this.notificationManager.Send(notification);

            if (!notification.Geofence.Repeat)
            {
                this.repository.Remove<AndroidNotification>(notificationId);
                this.notificationManager.DeleteImage(notification.Id);
                await this.geofenceManager
                    .StopMonitoring(region.Identifier)
                    .ConfigureAwait(false);
            }
        }
    }


    public void ProcessAlarm(Intent intent)
    {
        // get notification for alarm
        // 0 is the only id that is never stored (Send assigns one) - negative ids are valid
        var id = intent.GetIntExtra(IntentNotificationKey, 0);
        if (id != 0)
        {
            var notification = this.repository.Get<AndroidNotification>(id.ToString());
            if (notification != null)
            {
                this.notificationManager.Send(notification);
                this.DeleteOrReschedule(notification);
            }
        }
    }


    // param MUST be typed AndroidNotification, not Notification - repository.Set<T> buckets by the
    // compile-time T, so a base Notification reference would persist the reschedule into the wrong
    // type bucket and it would vanish from GetPendingNotifications/Cancel (which read AndroidNotification).
    void DeleteOrReschedule(AndroidNotification notification)
    {
        if (notification.RepeatInterval == null)
        {
            this.repository.Remove<AndroidNotification>(notification.Id.ToString());
            this.notificationManager.DeleteImage(notification.Id);
        }
        else
        {
            // if repeating, set next time
            notification.ScheduleDate = notification.RepeatInterval.CalculateNextAlarm();
            this.repository.Set(notification);

            this.notificationManager.SetAlarm(notification);
        }
    }
}
