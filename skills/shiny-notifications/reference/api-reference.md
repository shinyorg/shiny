# Shiny.Notifications API Reference

## Installation

```xml
<PackageReference Include="Shiny.Notifications" />
```

**Supported Platforms:** iOS, Mac Catalyst, macOS, Android, Windows (Linux via `Shiny.Notifications.Linux`)

**Dependencies:** Shiny.Core, Shiny.Geofencing (Android only - geofence-triggered notifications), Shiny.Support.Repositories

## Namespace

```csharp
using Shiny.Notifications;
```

Registration extension methods are in the `Shiny` namespace.

---

## Registration

### ServiceCollectionExtensions (namespace: Shiny)

```csharp
// All platforms
public static IServiceCollection AddNotifications(this IServiceCollection services, Type? delegateType = null);
public static IServiceCollection AddNotifications<TDelegate>(this IServiceCollection services) where TDelegate : INotificationDelegate;

// iOS / Mac Catalyst only
public static IServiceCollection AddNotifications(this IServiceCollection services, Type? delegateType = null, IosConfiguration? configuration = null);
public static IServiceCollection AddNotifications<TDelegate>(this IServiceCollection services, IosConfiguration? configuration = null) where TDelegate : INotificationDelegate;

// Android only - group summaries, MessagingStyle options
public static IServiceCollection AddNotifications(this IServiceCollection services, AndroidConfiguration configuration);
public static IServiceCollection AddNotifications<TDelegate>(this IServiceCollection services, AndroidConfiguration configuration) where TDelegate : INotificationDelegate;
```

---

## Core Interfaces

### INotificationManager

The primary interface for managing local notifications. Injected via DI.

```csharp
public interface INotificationManager
{
    // Channel management
    void AddChannel(Channel channel);
    void RemoveChannel(string channelId);
    void ClearChannels();
    Channel? GetChannel(string channelId);
    IList<Channel> GetChannels();

    // Permissions
    Task<AccessState> GetCurrentAccess(AccessRequestFlags flags = AccessRequestFlags.Notification);
    Task<AccessState> RequestAccess(AccessRequestFlags flags = AccessRequestFlags.Notification);
    Task<NotificationAccessStatus> GetAccessStatus();              // default member: State only unless the platform overrides
    Task<bool> OpenSettings(string? channelId = null);             // channelId used on Android; false where unsupported (Linux)

    // Notification CRUD
    Task<Notification>? GetNotification(int notificationId);
    Task Cancel(int id);
    Task Cancel(int id, CancelScope scope);                        // DisplayedOnly keeps the schedule; Pending leaves it on screen
    Task Cancel(CancelScope cancelScope = CancelScope.All);
    Task<IList<Notification>> GetPendingNotifications();
    Task<IList<DeliveredNotification>> GetDeliveredNotifications(); // what is in the tray / notification center now
    Task Send(Notification notification);

    // The tap/action that started this process (null on Windows/Linux; a heuristic on Apple)
    NotificationResponse? LaunchResponse { get; }
}
```

> `GetDeliveredNotifications`, `Cancel(int, CancelScope)`, `LaunchResponse` and `OpenSettings` are new required members
> (breaking for custom implementations / test fakes); `GetAccessStatus` has a default implementation.

### INotificationDelegate

Implement this interface to handle when a user taps or interacts with a notification.

```csharp
public interface INotificationDelegate
{
    Task OnEntry(NotificationResponse response);                              // tap / action / text reply
    Task OnReceived(Notification notification) => Task.CompletedTask;         // delivered (also when hidden by OnPresenting)
    Task OnDismissed(Notification notification) => Task.CompletedTask;        // user swiped it away - never OnEntry
    ValueTask<NotificationPresentation> OnPresenting(Notification notification, NotificationPresentation proposed)
        => ValueTask.FromResult(proposed);                                    // return Hidden to skip showing it
    Task OnAccessChanged(AccessState state) => Task.CompletedTask;            // user changed access in settings
}
```

| Member | Android | iOS / Mac Catalyst / macOS | Windows | Linux |
|---|---|---|---|---|
| `OnReceived` | always (broadcast receiver) | while the app runs | immediate sends | after Notify succeeds |
| `OnPresenting` | every notification | foreground only | immediate sends | immediate + in-process scheduled |
| `OnDismissed` | delete intent (not the `ExpiresAfter` timeout) | custom dismiss action | toasts shown by this process | close reason 2 |
| `OnAccessChanged` | broadcast (API 28) + foreground, blocked channels too | on becoming active | at app start | never |

### IChannelManager

Lower-level channel management interface (registered internally, also available via DI).

```csharp
public interface IChannelManager
{
    void Add(Channel channel);
    void Remove(string channelId);
    void Clear();
    Channel? Get(string channelId);
    IList<Channel> GetAll();
}
```

### ICanManageBadge

Extended interface for platforms that support badge management - implemented on iOS, Mac Catalyst and macOS (the Dock tile badge); not on Android or Windows. Check with `is` cast on `INotificationManager`, or use `TrySetBadge` / `TryGetBadge`.

```csharp
public interface ICanManageBadge : INotificationManager
{
    Task SetBadge(int value);
    Task<int> GetBadge();
}
```

---

## Models

### Notification

```csharp
public class Notification : IRepositoryEntity
{
    public int Id { get; set; }                                    // Auto-assigned if not set
    public string? Title { get; set; }
    public string? Message { get; set; }                           // Required
    public string? Subtitle { get; set; }                          // Apple subtitle, Android sub-text, Windows 2nd line, Linux appended to body
    public string? Channel { get; set; }                           // Channel identifier
    public IDictionary<string, string> Payload { get; set; }       // Custom key-value data
    public string? ImageUri { get; set; }                          // https URL, file:// URI, local path or resource://<name> - stored at Send
    [JsonIgnore] public byte[]? ImageData { get; set; }            // image bytes when ImageUri is null - never persisted
    public bool Silent { get; set; }                               // List | Badge: no sound/vibration/banner
    public string? Sound { get; set; }                             // per-notification sound; IGNORED on Android (channel owns sound)
    public NotificationPresentation? Presentation { get; set; }    // proposal passed to OnPresenting; wins over Silent
    public TimeSpan? ExpiresAfter { get; set; }                    // removed from the list after this (best effort on Apple; Linux closes it itself - GNOME ignores expire_timeout)
    public int? BadgeCount { get; set; }                           // App icon badge (0 to clear)
    public string? Thread { get; set; }                            // iOS: Thread, Android: Group (+ automatic group summary)

    // Triggers (only one allowed per notification)
    public DateTimeOffset? ScheduleDate { get; set; }              // One-time scheduled
    public GeofenceTrigger? Geofence { get; set; }                 // Location-triggered
    public IntervalTrigger? RepeatInterval { get; set; }           // Repeating

    // Communication (messaging) notifications - iOS/Mac Catalyst/macOS INSendMessageIntent, Android MessagingStyle
    public NotificationPerson? Sender { get; set; }                // makes it a communication notification; Message = the message text
    public string? ConversationId { get; set; }                    // default: Sender.Id; requires Sender
    public string? ConversationTitle { get; set; }                 // group conversation name; requires Sender
    public IReadOnlyList<NotificationPerson>? Recipients { get; set; } // group members; requires Sender
}
```

### NotificationPerson

```csharp
public record NotificationPerson(
    string Id,                                                     // your stable user id (iOS custom identifier, Android Person key)
    string DisplayName,
    string? AvatarUri = null,                                      // https URL, file:// URI or local path - read at Send (sender only)
    string? Handle = null,                                         // email / phone the OS matches to contacts & Focus
    NotificationPersonHandleType HandleType = NotificationPersonHandleType.Unknown // Unknown | EmailAddress | PhoneNumber
);
```

### Channel

```csharp
public class Channel : IRepositoryEntity
{
    public static Channel Default { get; }                         // Identifier="Notifications", Importance=Low

    public string Identifier { get; set; }                         // Required
    public string? Description { get; set; }
    public List<ChannelAction> Actions { get; set; }
    public ChannelImportance Importance { get; set; }              // Default: Normal
    public ChannelSound Sound { get; set; }                        // Default: Default
    public string? CustomSoundPath { get; set; }                   // Required when Sound=Custom

    public static Channel Create(string id, params ChannelAction[] actions);
}
```

### ChannelAction

```csharp
public class ChannelAction
{
    public string Identifier { get; set; }                         // Required
    public string Title { get; set; }                              // Required
    public ChannelActionType ActionType { get; set; }              // Default: None
    public bool RequiresUnlock { get; set; }                       // Device must be unlocked before the action runs (iOS/macOS, Android 12+; ignored on Windows/Linux)
    public string? Icon { get; set; }                              // Android drawable | SF Symbol or "asset:<name>" (iOS 15/macOS 12) | Windows image; Linux ignores
    public string? TextInputPlaceholder { get; set; }              // TextReply placeholder / Android label (default Title)
    public string? TextInputButtonTitle { get; set; }              // TextReply send button, iOS/macOS (default Title)
    public List<string>? ReplyChoices { get; set; }                // TextReply canned replies - Android only
    public bool AllowFreeFormInput { get; set; } = true;           // Android: false = ReplyChoices only (needs choices)

    public static ChannelAction Create(string id, ChannelActionType actionType = ChannelActionType.None);
    public static ChannelAction Create(string id, ChannelActionType actionType, bool requiresUnlock);
    public static ChannelAction Create(string id, string title, ChannelActionType actionType = ChannelActionType.None);
    public static ChannelAction Create(string id, string title, ChannelActionType actionType, bool requiresUnlock);
}
```

### GeofenceTrigger

```csharp
public class GeofenceTrigger
{
    public bool Repeat { get; set; }
    public Position? Center { get; set; }                          // Required (from Shiny.Core)
    public Distance? Radius { get; set; }                          // Required (from Shiny.Core)
    public bool NotifyOnEntry { get; set; } = true;                // at least one of NotifyOnEntry / NotifyOnExit
    public bool NotifyOnExit { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }                 // must be in the future; Android native, iOS best effort (next active)
    public bool IsExpired(DateTimeOffset now);
}
```

### IntervalTrigger

```csharp
public class IntervalTrigger
{
    public DayOfWeek? DayOfWeek { get; set; }                      // Optional: restrict to a specific day
    public TimeSpan? TimeOfDay { get; set; }                       // Daily/weekly recurrence (max 24h)
    public TimeSpan? Interval { get; set; }                        // Raw interval recurrence
    public int? DayOfMonth { get; set; }                           // 1-31 with TimeOfDay = monthly (months without the day skipped)
    public int? Month { get; set; }                                // 1-12 with DayOfMonth = yearly
    public DateTimeOffset? StartAt { get; set; }                   // Interval: first fire (anchor); TimeOfDay: nothing before it
    public DateTimeOffset? EndAt { get; set; }                     // nothing after; leaves pending when finished

    // Set either TimeOfDay OR Interval, not both. DayOfMonth needs TimeOfDay, not DayOfWeek. Month needs DayOfMonth.
    public DateTimeOffset? GetNextOccurrence();                    // null once finished - prefer this
    public DateTime CalculateNextAlarm();                          // throws once past EndAt
}
```

On Apple, anything with `EndAt`, an interval anchored with `StartAt`, or a calendar rule with a future `StartAt` is
scheduled as individual occurrences (`MaxExpandedOccurrences`, default 16, ids `<id>#<n>`) and topped up when the app
starts/becomes active/receives or taps a notification - it **stops after those if the app is never opened**. iOS allows
64 pending requests per app (logged when capped). Open-ended monthly/yearly use native repeating calendar triggers.

### DeliveredNotification / NotificationAccessStatus

```csharp
public record DeliveredNotification(Notification Notification, DateTimeOffset DeliveredAt);
// Notifications posted by other libraries (push) carry only Id, Title, Message, Channel

public record NotificationAccessStatus(
    AccessState State,
    bool? Alert = null, bool? Sound = null, bool? Badge = null,       // Apple
    bool? Provisional = null, bool? CriticalAlert = null,              // Apple
    bool? TimeSensitive = null, bool? CarPlay = null,                  // Apple (CarPlay iOS only)
    bool? ExactAlarms = null, bool? FullScreenIntent = null,           // Android (true below API 31 / 34)
    bool? DoNotDisturbAccess = null,                                   // Android
    IReadOnlyList<string>? BlockedChannels = null                      // Android - Shiny channel ids
);   // null = the platform has no such permission
```

### NotificationResponse

```csharp
public record NotificationResponse(
    Notification Notification,                                     // The original notification
    string? ActionIdentifier,                                      // Which action was tapped
    string? Text                                                   // Text reply (if TextReply action)
);
```

### IosConfiguration (iOS / Mac Catalyst only)

```csharp
public record IosConfiguration(
    UNAuthorizationOptions UNAuthorizationOptions =
        UNAuthorizationOptions.Alert | UNAuthorizationOptions.Badge | UNAuthorizationOptions.Sound,
    UNNotificationPresentationOptions PresentationOptions =
        UNNotificationPresentationOptions.Banner | UNNotificationPresentationOptions.Badge | UNNotificationPresentationOptions.Sound
)
{
    public int MaxExpandedOccurrences { get; init; } = 16;         // occurrences scheduled ahead for non-native repeats
}

// usage
services.AddNotifications<MyDelegate>(new IosConfiguration { MaxExpandedOccurrences = 32 });
```

`MacConfiguration` (macOS) has the same `MaxExpandedOccurrences`; register your own instance with
`services.AddSingleton(new MacConfiguration { MaxExpandedOccurrences = 32 })` before `AddNotifications` (it uses `TryAdd`).

---

## Enums

### AccessRequestFlags

```csharp
namespace Shiny.Notifications;

[Flags]
public enum AccessRequestFlags
{
    Notification = 0,
    LocationAware = 1,
    TimeSensitivity = 2,
    FullScreenIntent = 4,       // Android 14+ settings screen; app declares USE_FULL_SCREEN_INTENT
    DoNotDisturbAccess = 8,     // Android settings screen; app declares ACCESS_NOTIFICATION_POLICY
    All = Notification | LocationAware | TimeSensitivity   // the two settings-screen flags are requested by name only
}
```

### NotificationPresentation

```csharp
[Flags]
public enum NotificationPresentation
{
    Hidden = 0,         // not shown; OnReceived still runs
    Banner = 1,         // banner / heads-up / popup
    List = 2,           // stays in the notification list
    Sound = 4,          // sound (and vibration on Android)
    Badge = 8,
    Default = Banner | List | Sound | Badge
}
```

### CancelScope

```csharp
public enum CancelScope
{
    DisplayedOnly,      // Only notifications currently shown on screen
    Pending,            // Only scheduled/triggered notifications not yet fired
    All                 // Everything (default)
}
```

### ChannelImportance

```csharp
public enum ChannelImportance
{
    Low = 1,
    Normal = 2,
    High = 3,
    Critical = 4
}
```

### ChannelSound

```csharp
public enum ChannelSound
{
    None,
    Default,
    High,
    Custom              // Requires CustomSoundPath on Channel
}
```

### ChannelActionType

```csharp
public enum ChannelActionType
{
    TextReply,          // Shows text input on the notification
    Destructive,        // Displayed with destructive styling
    OpenApp,            // Opens the app when tapped
    None                // Default -- no special behavior
}
```

---

## Platform-Specific Types

### Android

#### AndroidNotification : Notification

```csharp
public class AndroidNotification : Notification
{
    public bool AutoCancel { get; set; }                           // Default: true
    public bool OnGoing { get; set; }                              // Persistent notification
    [Obsolete] public string? Ticket { get; set; }                // misspelling - forwards to Ticker; use Ticker
    public string? Category { get; set; }
    public string? SmallIconResourceName { get; set; }             // Android drawable resource name
    public string? LargeIconResourceName { get; set; }
    public string? ColorResourceName { get; set; }
    public bool UseBigTextStyle { get; set; }
    public Type? LaunchActivityType { get; set; }                  // null = AndroidConfiguration.LaunchActivityType
    public ActivityFlags? LaunchActivityFlags { get; set; }        // null = AndroidConfiguration.LaunchActivityFlags
    public string? Ticker { get; set; }

    public AndroidProgress? Progress { get; set; }                 // progress bar - UpdateProgress(id, current)
    public bool FullScreenIntent { get; set; }                     // needs USE_FULL_SCREEN_INTENT (+ AccessRequestFlags.FullScreenIntent on 14+)
    public bool UsesChronometer { get; set; }
    public bool ChronometerCountDown { get; set; }                 // API 24+
    public DateTimeOffset? When { get; set; }                      // shown time / chronometer base
    public bool ShowWhen { get; set; } = true;
    public bool Colorized { get; set; }                            // uses ColorResourceName (foreground service / media)
    public List<string>? InboxLines { get; set; }                  // InboxStyle
    public NotificationVisibility? Visibility { get; set; }        // lock screen visibility
    public string? Tag { get; set; }                               // posted/cancelled as (tag, id)
    public bool OnlyAlertOnce { get; set; }
    public bool LaunchAppOnTap { get; set; } = true;               // false: OnEntry runs in the background, app not opened
    public string? ShortcutId { get; set; }                        // ignored for Sender conversations
    public AndroidAlarmMode AlarmMode { get; set; } = AndroidAlarmMode.Auto;
    public bool WakeDevice { get; set; } = true;                   // RTC_WAKEUP vs RTC
    public TimeSpan? MaxDeliveryDelay { get; set; }                // drop an alarm firing later than ScheduleDate + this
}

public record AndroidProgress(int Max, int Current, bool Indeterminate = false);

public enum AndroidAlarmMode { Auto, Inexact, InexactAllowWhileIdle, Exact, ExactAllowWhileIdle, AlarmClock }
// Exact* / AlarmClock without exact alarm access fall back to Auto (logged)
```

Style precedence: `Sender` > image > `InboxLines` > `UseBigTextStyle` (the ignored one is logged).

#### AndroidNotificationExtensions (Android only, on INotificationManager)

```csharp
public static void AddChannelGroup(this INotificationManager manager, AndroidChannelGroup group);
public static void RemoveChannelGroup(this INotificationManager manager, string groupId);   // its channels go too
public static IList<AndroidChannelGroup> GetChannelGroups(this INotificationManager manager);
public static Task UpdateProgress(this INotificationManager manager, int id, int current, int? max = null);
public static Task StartForeground(this INotificationManager manager, AndroidNotification notification, ForegroundService serviceType);
public static void StopForeground(this INotificationManager manager, bool removeNotification = true);

public record AndroidChannelGroup(string Id, string Name, string? Description = null);
```

`StartForeground` validates the manifest first (declared service type covers the requested type, each type's
`FOREGROUND_SERVICE_*` permission, no `None` type on 14+) and throws `InvalidOperationException` with the reason when a
check fails or Android refuses (background start on 12+). It skips `OnPresenting`/`OnReceived`. Android 15 caps
`dataSync`/`mediaProcessing` at 6 hours a day; Shiny stops the service on that timeout. The app manifest must declare the service with its type (Android 10+):

```xml
<uses-permission android:name="android.permission.FOREGROUND_SERVICE" />
<uses-permission android:name="android.permission.FOREGROUND_SERVICE_DATA_SYNC" />
<application>
  <service android:name="com.shiny.notifications.ShinyNotificationForegroundService"
           android:foregroundServiceType="dataSync"
           android:exported="false" />
</application>
```

Full-screen intents and Do Not Disturb access need permissions Shiny never adds itself:

```xml
<uses-permission android:name="android.permission.USE_FULL_SCREEN_INTENT" />
<uses-permission android:name="android.permission.ACCESS_NOTIFICATION_POLICY" />
```

#### AndroidConfiguration

```csharp
public record AndroidConfiguration
{
    public ActivityFlags LaunchActivityFlags { get; init; } = ActivityFlags.NewTask | ActivityFlags.ClearTask; // tap launch flags, app-wide
    public Type? LaunchActivityType { get; init; }                             // null = package launcher activity
    public bool AutoGroupSummary { get; init; } = true;                        // summary once 2+ on screen share a Thread
    public string GroupSummaryTextFormat { get; init; } = "{0} new notifications"; // {0} = count - localize it
    public int GroupSummaryMaxLines { get; init; } = 5;                        // InboxStyle lines, newest first
    public string MessagingUserDisplayName { get; init; } = "You";             // MessagingStyle user (shown on replies)
    public bool AppendRepliesToConversation { get; init; } = true;             // TextReply on a Sender notification joins the conversation
}
```

#### AndroidChannel : Channel

```csharp
public class AndroidChannel : Channel
{
    public bool? Blockable { get; set; }
    public bool? AllowBubbles { get; set; }
    public bool? ShowBadge { get; set; }
    public bool? EnableLights { get; set; }
    public bool? EnableVibration { get; set; }
    public bool? BypassDnd { get; set; }
    public NotificationVisibility? LockscreenVisibility { get; set; }
    public long[]? VibrationPattern { get; set; }                  // also turns vibration on
    public string? LightColorResourceName { get; set; }            // also turns lights on
    public Android.Media.AudioUsageKind? AudioUsage { get; set; }  // null: Alarm for Critical, else Notification
    public string? Group { get; set; }                             // AndroidChannelGroup id
    public bool RecreateOnChange { get; set; }                     // changed sound/vibration/lights/importance/usage -> new native channel <id>.<hash>
}
```

A `ChannelSound.Custom` channel whose `CustomSoundPath` is a real file is copied into Shiny's folder and served through
Shiny's own content provider (`content://`) with read access granted to the system UI - no manifest change.

### iOS / Mac Catalyst

#### AppleNotification : Notification

```csharp
public class AppleNotification : Notification
{
    public string? FilterCriteria { get; set; }
    public double RelevanceScore { get; set; }
    public string? TargetContentIdentifier { get; set; }
    [JsonIgnore] public UNNotificationAttachment[]? Attachments { get; set; }   // not persisted
    public UNNotificationInterruptionLevel? InterruptionLevel { get; set; }      // overrides the channel mapping - use *2 members
    public float? CriticalSoundVolume { get; set; }                              // 0-1; critical + authorized only
    public bool? HideThumbnail { get; set; }
    public AppleClipRect? ThumbnailClippingRect { get; set; }                    // unit rect
}

public record AppleClipRect(double X, double Y, double Width, double Height);
```

`Subtitle` moved to the base `Notification` (breaking for binaries; source compatible). Use
`UNNotificationInterruptionLevel.Active2 / Passive2 / TimeSensitive2 / Critical2` - the original members carry the wrong
native values. Default mapping from channel importance: Low = Passive, High = TimeSensitive, Critical = Critical, else
Active (Critical channels were wrongly sent as Active before 7.5). `Notification.Sound` overrides the channel sound
(critical variant when critical and authorized). Every category gets `CustomDismissAction` so dismissals reach `OnDismissed`.

#### AppleChannel : Channel

```csharp
public class AppleChannel : Channel
{
    public string[]? IntentIdentifiers { get; set; }
    public UNNotificationCategoryOptions CategoryOptions { get; set; }  // Default: None
}
```

---

## Extension Methods

### NotificationExtensions (namespace: Shiny.Notifications)

```csharp
public static class NotificationExtensions
{
    // Convenience send with simple parameters
    public static Task Send(
        this INotificationManager notifications,
        string title,
        string message,
        string? channel = null,
        DateTime? scheduleDate = null
    );

    // Automatically determines required AccessRequestFlags from notification properties
    public static Task<AccessState> RequestRequiredAccess(
        this INotificationManager notificationManager,
        Notification notification
    );

    // Validates a notification (called internally before send)
    public static void AssertValid(this Notification notification);

    // ConversationId, or Sender.Id; null without a Sender
    public static string? GetConversationId(this Notification notification);

    // Sender set and (ConversationTitle set or 2+ Recipients)
    public static bool IsGroupConversation(this Notification notification);

    // ImageUri or ImageData set
    public static bool HasImage(this Notification notification);

    // Cancel several ids within a scope
    public static Task Cancel(this INotificationManager notifications, IEnumerable<int> ids, CancelScope scope = CancelScope.All);

    // Cancel every pending and/or delivered notification matching the predicate; returns the count cancelled
    public static Task<int> Cancel(this INotificationManager notifications, Func<Notification, bool> predicate, CancelScope scope = CancelScope.All);
}
```

### FeatureBadges (namespace: Shiny.Notifications)

```csharp
public static class FeatureBadges
{
    // Tries to set badge if platform supports it; returns true on success
    public static Task<bool> TrySetBadge(this INotificationManager manager, int value);

    // Tries to get badge if platform supports it; returns (true, value) or (false, null)
    public static Task<(bool Success, int? Value)> TryGetBadge(this INotificationManager manager);
}
```

### ChannelExtensions (namespace: Shiny.Notifications)

```csharp
public static class ChannelExtensions
{
    // Validates channel configuration (called internally)
    public static void AssertValid(this Channel channel);
    public static void AssertValid(this ChannelAction action);
}
```

---

## Usage Examples

### 1. Basic Immediate Notification

```csharp
public class MyViewModel
{
    readonly INotificationManager notificationManager;

    public MyViewModel(INotificationManager notificationManager)
    {
        this.notificationManager = notificationManager;
    }

    public async Task SendNotification()
    {
        var access = await this.notificationManager.RequestAccess();
        if (access != AccessState.Available)
            return;

        await this.notificationManager.Send("Hello", "This is a test notification");
    }
}
```

### 2. Scheduled Notification

```csharp
var access = await notificationManager.RequestAccess(AccessRequestFlags.TimeSensitivity);
if (access != AccessState.Available)
    return;

await notificationManager.Send(new Notification
{
    Title = "Reminder",
    Message = "Don't forget your appointment!",
    ScheduleDate = DateTimeOffset.Now.AddHours(1)
});
```

### 3. Repeating Notification (Daily at 9 AM)

```csharp
await notificationManager.Send(new Notification
{
    Title = "Daily Reminder",
    Message = "Time to check in!",
    RepeatInterval = new IntervalTrigger
    {
        TimeOfDay = new TimeSpan(9, 0, 0)
    }
});
```

### 4. Repeating Notification (Every Monday at 8 AM)

```csharp
await notificationManager.Send(new Notification
{
    Title = "Weekly Standup",
    Message = "Join the team meeting",
    RepeatInterval = new IntervalTrigger
    {
        DayOfWeek = DayOfWeek.Monday,
        TimeOfDay = new TimeSpan(8, 0, 0)
    }
});
```

### 5. Geofence-Triggered Notification

```csharp
var access = await notificationManager.RequestAccess(AccessRequestFlags.LocationAware);
if (access != AccessState.Available)
    return;

await notificationManager.Send(new Notification
{
    Title = "Welcome!",
    Message = "You have arrived at the office",
    Geofence = new GeofenceTrigger
    {
        Center = new Position(43.6532, -79.3832),
        Radius = Distance.FromMeters(200),
        Repeat = true
    }
});
```

### 6. Notification with Channel and Actions

```csharp
// Create channel with interactive actions
notificationManager.AddChannel(new Channel
{
    Identifier = "messages",
    Description = "Message notifications",
    Importance = ChannelImportance.High,
    Sound = ChannelSound.High,
    Actions = new List<ChannelAction>
    {
        ChannelAction.Create("reply", "Reply", ChannelActionType.TextReply),
        ChannelAction.Create("dismiss", "Dismiss", ChannelActionType.Destructive)
    }
});

// Send notification on that channel
await notificationManager.Send(new Notification
{
    Title = "New Message",
    Message = "You have a new message from John",
    Channel = "messages",
    Payload = new Dictionary<string, string>
    {
        { "senderId", "123" },
        { "conversationId", "456" }
    }
});
```

### 7. Handling Notification Responses

```csharp
public class MyNotificationDelegate : INotificationDelegate
{
    readonly INavigationService nav;

    public MyNotificationDelegate(INavigationService nav)
    {
        this.nav = nav;
    }

    public async Task OnEntry(NotificationResponse response)
    {
        var notification = response.Notification;

        if (response.ActionIdentifier == "reply" && response.Text != null)
        {
            // Handle text reply action
            await SendReply(response.Text, notification.Payload["conversationId"]);
        }
        else if (notification.Payload.TryGetValue("conversationId", out var convoId))
        {
            // Navigate to conversation
            await this.nav.GoTo($"conversations/{convoId}");
        }
    }
}
```

### 8. Badge Management

```csharp
// Try to set badge (returns false if platform doesn't support it)
var success = await notificationManager.TrySetBadge(5);

// Try to get badge
var (hasValue, badge) = await notificationManager.TryGetBadge();
if (hasValue)
{
    Console.WriteLine($"Badge count: {badge}");
}

// Clear badge
await notificationManager.TrySetBadge(0);
```

### 9. Android-Specific Notification

```csharp
#if ANDROID
await notificationManager.Send(new AndroidNotification
{
    Title = "Download Complete",
    Message = "Your file has been downloaded",
    SmallIconResourceName = "ic_download",
    LargeIconResourceName = "ic_download_large",
    ColorResourceName = "notification_color",
    UseBigTextStyle = true,
    AutoCancel = true,
    Category = "download"
});
#endif
```

### 10. iOS-Specific Notification

```csharp
#if IOS || MACCATALYST
await notificationManager.Send(new AppleNotification
{
    Title = "Photo Shared",
    Subtitle = "From Jane",                 // base Notification property
    Message = "Jane shared a new photo with you",
    RelevanceScore = 0.8,
    TargetContentIdentifier = "photo-123",
    InterruptionLevel = UNNotificationInterruptionLevel.TimeSensitive2
});
#endif
```

### 11. Managing Pending Notifications

```csharp
// Get all pending notifications
var pending = await notificationManager.GetPendingNotifications();

// Cancel a specific notification
await notificationManager.Cancel(notificationId);

// Cancel only displayed notifications
await notificationManager.Cancel(CancelScope.DisplayedOnly);

// Cancel only pending/scheduled notifications
await notificationManager.Cancel(CancelScope.Pending);

// Cancel all notifications
await notificationManager.Cancel(CancelScope.All);

// What is on screen right now
var delivered = await notificationManager.GetDeliveredNotifications();

// One notification: off the tray but keep its repeat / stop the repeat but leave it showing
await notificationManager.Cancel(notificationId, CancelScope.DisplayedOnly);
await notificationManager.Cancel(notificationId, CancelScope.Pending);

// By predicate
await notificationManager.Cancel(n => n.Payload.TryGetValue("orderId", out var o) && o == "1234");
```

### 13. Monthly reminder for a year

```csharp
await notificationManager.Send(new Notification
{
    Title = "Rent",
    Message = "Rent is due",
    RepeatInterval = new IntervalTrigger
    {
        DayOfMonth = 1,
        TimeOfDay = new TimeSpan(9, 0, 0),
        EndAt = DateTimeOffset.Now.AddYears(1)
    }
});
```

### 14. Launch navigation, settings, access status

```csharp
if (notificationManager.LaunchResponse is { } launch && launch.Notification.Payload.TryGetValue("route", out var route))
    await nav.GoTo(route);

var status = await notificationManager.GetAccessStatus();
if (status.State != AccessState.Available)
    await notificationManager.OpenSettings();
```

### 15. Android progress + foreground service

```csharp
#if ANDROID
await notificationManager.StartForeground(
    new AndroidNotification { Id = 10, Title = "Syncing", Message = "Starting", Progress = new AndroidProgress(100, 0), OnlyAlertOnce = true },
    Android.Content.PM.ForegroundService.TypeDataSync
);
for (var i = 1; i <= 100; i++)
{
    await DoWork(i);
    await notificationManager.UpdateProgress(10, i);
}
notificationManager.StopForeground();
#endif
```

### 12. Custom Sound Channel

```csharp
notificationManager.AddChannel(new Channel
{
    Identifier = "custom-alerts",
    Importance = ChannelImportance.High,
    Sound = ChannelSound.Custom,
    CustomSoundPath = "alarm_sound"       // platform-specific resource path
});
```

---

## Troubleshooting

### Notification not appearing

1. Ensure `RequestAccess()` returns `AccessState.Available` before sending.
2. On Android 13+, the POST_NOTIFICATIONS permission must be granted at runtime -- `RequestAccess()` handles this.
3. On iOS, check that the user has not disabled notifications in system settings.
4. Ensure the `Notification.Message` property is set (it is required).
5. On Windows, unpackaged apps cannot query `ToastNotifier.Setting`, so `RequestAccess()`/`GetCurrentAccess()` return `AccessState.Available` (the real setting is unknown). To actually display toasts, an unpackaged app must register its AUMID (Start Menu shortcut + COM activator).

### Scheduled notification not firing

1. Ensure `RequestAccess(AccessRequestFlags.TimeSensitivity)` is called and returns `AccessState.Available`.
2. Verify `ScheduleDate` is set in the future -- past dates will throw during validation.
3. Do not mix `ScheduleDate` with `RepeatInterval` or `Geofence` on the same notification.
4. **Android exact alarms:** On Android 12+ (API 31), exact alarms require the `SCHEDULE_EXACT_ALARM`/`USE_EXACT_ALARM` special-access permission. If it is not granted, Shiny falls back to an **inexact** alarm so the notification still fires (the OS may delay it). For exact, on-time delivery, request `AccessRequestFlags.TimeSensitivity` (sends the user to the exact-alarm settings screen) and declare the permission in `AndroidManifest.xml`. Pick **one** of two setups:
   - **Most apps** (notifications are a feature): declare `<uses-permission android:name="android.permission.SCHEDULE_EXACT_ALARM" />` with **no** `maxSdkVersion`. Auto-granted on API 31-32, user-grantable via the `TimeSensitivity` settings prompt on API 33+.
   - **Alarm-clock / reminder apps** (core function): `SCHEDULE_EXACT_ALARM` with `android:maxSdkVersion="32"` **plus** `USE_EXACT_ALARM` (auto-granted, non-revocable on API 33+; Google Play policy restricted to alarm/timer/calendar apps).
   - **Trap:** capping `SCHEDULE_EXACT_ALARM` at `maxSdkVersion="32"` *without* also adding `USE_EXACT_ALARM` leaves the app with no exact-alarm permission on API 33+ - `CanScheduleExactAlarms()` returns `false`, the "Alarms & reminders" toggle is **greyed out and unchecked**, and notifications silently use the inexact fallback. After changing the manifest, fully uninstall/reinstall the app (permissions are evaluated at install time).

### Geofence notification not firing

1. Ensure `RequestAccess(AccessRequestFlags.LocationAware)` returns `AccessState.Available`.
2. Verify both `Center` and `Radius` are set on the `GeofenceTrigger`.
3. On iOS, location "Always" permission is required for geofence notifications.

### Channel validation errors

1. `Channel.Identifier` is required and must not be empty.
2. If `Sound` is set to `ChannelSound.Custom`, you must also set `CustomSoundPath`.
3. If `Sound` is NOT `ChannelSound.Custom`, `CustomSoundPath` must be null/empty.
4. `ChannelAction.Identifier` and `ChannelAction.Title` are both required.

### Badge not working

1. Use `TrySetBadge` / `TryGetBadge` extension methods -- they return false if the platform does not support badges (Android and Windows). iOS, Mac Catalyst and macOS support them.
2. `BadgeCount` on a notification is only valid for immediate (non-triggered) notifications.

### Default channel cannot be removed

The default channel (`Identifier = "Notifications"`) cannot be removed. Attempting to call `RemoveChannel("Notifications")` will throw an `InvalidOperationException`.

### IntervalTrigger validation errors

1. You must set either `TimeOfDay` or `Interval`, but not both.
2. `TimeOfDay` must be within 24 hours (total minutes less than 1440).

### Android small icon not showing

1. Create an Android drawable resource named `notification`, or
2. Set `SmallIconResourceName` on `AndroidNotification` to a valid drawable resource name.
3. If neither is found, an `InvalidOperationException` is thrown.
