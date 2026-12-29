using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using Android.App;
using Android.Content;
using AndroidX.Core.App;

namespace Shiny.Notifications;


public class AndroidNotification : Notification
{
    public bool AutoCancel { get; set; } = true;
    public bool OnGoing { get; set; }

    [Obsolete("Misspelling of Ticker, which is the property applied to the notification - this now forwards to it")]
    public string? Ticket
    {
        get => this.Ticker;
        set => this.Ticker = value;
    }

    public string? Category { get; set; }
    public string? SmallIconResourceName { get; set; }
    public string? LargeIconResourceName { get; set; }
    public string? ColorResourceName { get; set; }
    public bool UseBigTextStyle { get; set; }
    /// <summary>
    /// The activity a tap opens. Null uses <see cref="AndroidConfiguration.LaunchActivityType"/>, and when that is null
    /// too, the package's launcher activity.
    /// </summary>
    /// <remarks>
    /// A <see cref="Type"/> can't be persisted, so a scheduled, repeating or geofence notification stores the activity's
    /// Java class name instead and opens it by that name when it fires.
    /// </remarks>
    [JsonIgnore]
    public Type? LaunchActivityType
    {
        get;
        set
        {
            field = value;
            this.LaunchActivityClassName = value == null ? null : Java.Lang.Class.FromType(value).Name;
        }
    }

    /// <summary>
    /// The Java class name of <see cref="LaunchActivityType"/> - what is persisted with a stored notification.
    /// </summary>
    [JsonInclude]
    internal string? LaunchActivityClassName { get; set; }

    /// <summary>
    /// The intent flags of the activity a tap opens. Null uses <see cref="AndroidConfiguration.LaunchActivityFlags"/>
    /// (default <c>NewTask | ClearTask</c>).
    /// </summary>
    public ActivityFlags? LaunchActivityFlags { get; set; }
    public string? Ticker { get; set; }

    /// <summary>
    /// Shows a progress bar - update it with <c>INotificationManager.UpdateProgress</c>.
    /// </summary>
    public AndroidProgress? Progress { get; set; }

    /// <summary>
    /// Launches the activity full screen when the notification arrives on a locked or idle device (an alarm or incoming
    /// call screen) - also sets high priority and, when <see cref="Category"/> is empty, the alarm category. The app must
    /// declare <c>USE_FULL_SCREEN_INTENT</c> itself, and on Android 14+ the user must allow it
    /// (<see cref="AccessRequestFlags.FullScreenIntent"/>); otherwise the notification is posted normally (logged).
    /// The activity is started without the notification extras, so it is not reported as a tap - it receives the
    /// notification id as the <see cref="AndroidNotificationProcessor.IntentFullScreenNotificationIdKey"/> int extra.
    /// </summary>
    public bool FullScreenIntent { get; set; }

    /// <summary>
    /// Shows a running timer from <see cref="When"/> (or the post time) instead of the time
    /// </summary>
    public bool UsesChronometer { get; set; }

    /// <summary>
    /// With <see cref="UsesChronometer"/>, counts down to <see cref="When"/> instead of up (Android 7+).
    /// </summary>
    public bool ChronometerCountDown { get; set; }

    /// <summary>
    /// The time shown on the notification (and the chronometer base). Null uses the post time.
    /// </summary>
    public DateTimeOffset? When { get; set; }

    /// <summary>
    /// Shows the time on the notification. Default: true.
    /// </summary>
    public bool ShowWhen { get; set; } = true;

    /// <summary>
    /// Fills the notification's background with <see cref="ColorResourceName"/> (Android only honours it for
    /// foreground-service and media notifications, and on some launchers for ongoing ones).
    /// </summary>
    public bool Colorized { get; set; }

    /// <summary>
    /// Shows the lines as an InboxStyle notification. A <see cref="Notification.Sender"/> or an image takes precedence.
    /// </summary>
    public List<string>? InboxLines { get; set; }

    /// <summary>
    /// How the notification shows on a secure lock screen. Null uses the channel's setting.
    /// </summary>
    public NotificationVisibility? Visibility { get; set; }

    /// <summary>
    /// The Android notification tag - posted and cancelled as (tag, id). Shiny still treats it as its own notification.
    /// </summary>
    public string? Tag { get; set; }

    /// <summary>
    /// Sounds/vibrates only the first time the notification is posted, not when it is updated with the same id.
    /// </summary>
    public bool OnlyAlertOnce { get; set; }

    /// <summary>
    /// False: a tap does not open the app - it goes to Shiny's broadcast receiver, so
    /// <see cref="INotificationDelegate.OnEntry"/> still runs (in the background). Default: true.
    /// </summary>
    public bool LaunchAppOnTap { get; set; } = true;

    /// <summary>
    /// The id of a published shortcut the notification belongs to. Ignored for a conversation (<see cref="Notification.Sender"/>),
    /// which publishes its own.
    /// </summary>
    public string? ShortcutId { get; set; }

    /// <summary>
    /// How AlarmManager schedules the notification. Exact modes need exact alarm access - without it they fall back to
    /// <see cref="AndroidAlarmMode.Auto"/> (logged). Default: Auto.
    /// </summary>
    public AndroidAlarmMode AlarmMode { get; set; } = AndroidAlarmMode.Auto;

    /// <summary>
    /// Wakes the device when the scheduled alarm fires (RTC_WAKEUP); false waits for the device to wake (RTC).
    /// Default: true.
    /// </summary>
    public bool WakeDevice { get; set; } = true;

    /// <summary>
    /// A scheduled notification whose alarm fires later than its schedule date plus this (the device was off, dozing
    /// or the app force-stopped) is dropped and logged; a repeating one is scheduled for its next occurrence.
    /// </summary>
    public TimeSpan? MaxDeliveryDelay { get; set; }
}


/// <summary>
/// A notification progress bar
/// </summary>
/// <param name="Max">The value at which the bar is full.</param>
/// <param name="Current">The current value.</param>
/// <param name="Indeterminate">Shows an indeterminate (animated) bar - Max and Current are ignored.</param>
public record AndroidProgress(int Max, int Current, bool Indeterminate = false);


/// <summary>
/// How AlarmManager schedules a notification
/// </summary>
public enum AndroidAlarmMode
{
    /// <summary>
    /// Exact and allowed while idle when exact alarm access is granted, otherwise inexact and allowed while idle
    /// </summary>
    Auto,

    /// <summary>
    /// AlarmManager.set - batched by the OS, deferred while the device dozes
    /// </summary>
    Inexact,

    /// <summary>
    /// AlarmManager.setAndAllowWhileIdle - inexact, but may fire in doze
    /// </summary>
    InexactAllowWhileIdle,

    /// <summary>
    /// AlarmManager.setExact - deferred while the device dozes. Needs exact alarm access.
    /// </summary>
    Exact,

    /// <summary>
    /// AlarmManager.setExactAndAllowWhileIdle. Needs exact alarm access.
    /// </summary>
    ExactAllowWhileIdle,

    /// <summary>
    /// AlarmManager.setAlarmClock - a user-visible alarm (shown in the status bar and lock screen), exempt from doze.
    /// Needs exact alarm access.
    /// </summary>
    AlarmClock
}
