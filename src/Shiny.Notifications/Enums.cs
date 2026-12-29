using System;

namespace Shiny.Notifications;

/// <summary>
/// Capabilities that can be requested or queried when checking notification permissions.
/// </summary>
[Flags]
public enum AccessRequestFlags
{
    /// <summary>
    /// Standard local notification permission.
    /// </summary>
    Notification = 0,

    /// <summary>
    /// Permission required to fire notifications based on a geofence trigger.
    /// </summary>
    LocationAware = 1,

    /// <summary>
    /// Permission allowing notifications to break through Do Not Disturb and be marked time-sensitive (iOS).
    /// </summary>
    TimeSensitivity = 2,

    /// <summary>
    /// Android 14+: access to full-screen intents (<c>AndroidNotification.FullScreenIntent</c>) - opens the system
    /// settings screen when it isn't granted. The app must declare <c>USE_FULL_SCREEN_INTENT</c> itself.
    /// </summary>
    FullScreenIntent = 4,

    /// <summary>
    /// Android: Do Not Disturb policy access - opens the system settings screen when it isn't granted. The app must
    /// declare <c>ACCESS_NOTIFICATION_POLICY</c> itself.
    /// </summary>
    DoNotDisturbAccess = 8,

    /// <summary>
    /// Notification, LocationAware and TimeSensitivity. FullScreenIntent and DoNotDisturbAccess open settings screens
    /// rather than prompts, so they are requested only by name.
    /// </summary>
    All = Notification | LocationAware | TimeSensitivity
}


/// <summary>
/// The scope of notifications affected by a cancel operation.
/// </summary>
public enum CancelScope
{
    /// <summary>
    /// Cancel only notifications currently shown to the user.
    /// </summary>
    DisplayedOnly,

    /// <summary>
    /// Cancel only pending (scheduled, repeating, or geofence-triggered) notifications that have not yet fired.
    /// </summary>
    Pending,

    /// <summary>
    /// Cancel both displayed and pending notifications.
    /// </summary>
    All,
}


/// <summary>
/// How a notification is presented. Seeds <see cref="INotificationDelegate.OnPresenting"/>; return <see cref="Hidden"/>
/// from it to skip showing the notification.
/// </summary>
[Flags]
public enum NotificationPresentation
{
    /// <summary>
    /// Not shown. <see cref="INotificationDelegate.OnReceived"/> still runs.
    /// </summary>
    Hidden = 0,

    /// <summary>
    /// A banner / heads-up / popup
    /// </summary>
    Banner = 1,

    /// <summary>
    /// Kept in the notification list (notification center, tray, action center)
    /// </summary>
    List = 2,

    /// <summary>
    /// Plays the sound (and vibration on Android)
    /// </summary>
    Sound = 4,

    /// <summary>
    /// Applies the badge
    /// </summary>
    Badge = 8,

    /// <summary>
    /// Everything
    /// </summary>
    Default = Banner | List | Sound | Badge
}
