using System.Collections.Generic;

namespace Shiny.Notifications;


/// <summary>
/// The detailed notification permission status. A null field means the platform has no such permission.
/// </summary>
/// <param name="State">Overall access, as <see cref="INotificationManager.GetCurrentAccess"/> reports it.</param>
/// <param name="Alert">Banners/alerts are allowed (Apple).</param>
/// <param name="Sound">Sounds are allowed (Apple).</param>
/// <param name="Badge">Badges are allowed (Apple).</param>
/// <param name="Provisional">Authorized provisionally - delivered quietly to the notification center (Apple).</param>
/// <param name="CriticalAlert">Critical alerts are allowed (Apple, needs the entitlement).</param>
/// <param name="TimeSensitive">Time-sensitive notifications are allowed (Apple).</param>
/// <param name="CarPlay">Notifications show in CarPlay (iOS).</param>
/// <param name="ExactAlarms">Exact alarms can be scheduled (Android 12+; true below).</param>
/// <param name="FullScreenIntent">Full-screen intents are allowed (Android 14+; true below).</param>
/// <param name="DoNotDisturbAccess">Do Not Disturb policy access is granted (Android).</param>
/// <param name="BlockedChannels">Channels the user turned off (Android).</param>
public record NotificationAccessStatus(
    AccessState State,
    bool? Alert = null,
    bool? Sound = null,
    bool? Badge = null,
    bool? Provisional = null,
    bool? CriticalAlert = null,
    bool? TimeSensitive = null,
    bool? CarPlay = null,
    bool? ExactAlarms = null,
    bool? FullScreenIntent = null,
    bool? DoNotDisturbAccess = null,
    IReadOnlyList<string>? BlockedChannels = null
);
