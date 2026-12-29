---
name: shiny-notifications
description: Cross-platform local notification management for .NET MAUI apps using Shiny, supporting scheduled, repeating, and geofence-triggered notifications with channels, badges, and interactive actions.
auto_invoke: true
triggers:
  - local notifications
  - notification manager
  - notification channel
  - notification delegate
  - push notification
  - scheduled notification
  - geofence notification
  - repeating notification
  - badge count
  - notification actions
  - RequiresUnlock
  - action requires unlock
  - Shiny.Notifications
  - INotificationManager
  - INotificationDelegate
  - notification permission
  - notification sound
  - reminders AI tools
  - Shiny.Notifications.Extensions.AI
  - AddNotificationAITools
  - NotificationAITools
  - ReminderAICapabilities
  - channel importance
  - notification image
  - notification picture
  - notification attachment
  - ImageUri
  - big picture notification
  - communication notification
  - messaging notification
  - chat notification
  - INSendMessageIntent
  - MessagingStyle
  - conversation
  - conversation shortcut
  - NotificationPerson
  - Sender
  - ConversationId
  - ConversationTitle
  - ShinyNotificationsCommunication
  - group summary
  - notification group
  - AndroidConfiguration
  - LaunchActivityFlags
  - LaunchActivityType
  - AutoGroupSummary
  - GroupSummaryTextFormat
  - inline reply
  - OnReceived
  - OnDismissed
  - OnPresenting
  - OnAccessChanged
  - NotificationPresentation
  - notification dismissed
  - foreground presentation
  - GetDeliveredNotifications
  - DeliveredNotification
  - delivered notifications
  - LaunchResponse
  - cold start notification
  - OpenSettings
  - notification settings
  - GetAccessStatus
  - NotificationAccessStatus
  - monthly notification
  - yearly notification
  - DayOfMonth
  - StartAt
  - EndAt
  - MaxExpandedOccurrences
  - NotifyOnExit
  - geofence exit notification
  - ExpiresAt
  - ExpiresAfter
  - Subtitle
  - Silent notification
  - Presentation
  - ImageData
  - resource image
  - action icon
  - ReplyChoices
  - TextInputPlaceholder
  - TextInputButtonTitle
  - AllowFreeFormInput
  - AndroidProgress
  - UpdateProgress
  - progress notification
  - FullScreenIntent
  - full-screen intent
  - USE_FULL_SCREEN_INTENT
  - ACCESS_NOTIFICATION_POLICY
  - DoNotDisturbAccess
  - StartForeground
  - StopForeground
  - foreground service notification
  - ShinyNotificationForegroundService
  - AndroidAlarmMode
  - AlarmClock
  - MaxDeliveryDelay
  - InboxLines
  - chronometer
  - AndroidChannelGroup
  - AddChannelGroup
  - channel group
  - VibrationPattern
  - RecreateOnChange
  - AudioUsage
  - InterruptionLevel
  - critical alert
  - CriticalSoundVolume
  - HideThumbnail
  - ThumbnailClippingRect
---

# Shiny Notifications

## When to Use This Skill

Use this skill when the user needs to:

- Send local notifications (immediate, scheduled, repeating, or geofence-triggered)
- Manage notification channels with importance levels, sounds, and actions
- Handle notification tap responses and interactive action buttons
- Request notification permissions on iOS and Android
- Manage app icon badge counts
- Configure platform-specific notification behavior (Android ongoing, iOS subtitles, etc.)

## Library Overview

| Item | Value |
|---|---|
| **NuGet Package** | `Shiny.Notifications` (iOS, Mac Catalyst, Android, macOS, Windows); `Shiny.Notifications.Linux` (Linux) |
| **Primary Namespace** | `Shiny.Notifications` |
| **Registration Namespace** | `Shiny` (extension methods on `IServiceCollection`) |
| **Platforms** | iOS, Mac Catalyst, Android, macOS, Windows, Linux |
| **Dependencies** | `Shiny.Core`, `Shiny.Geofencing` (Android only - geofence-triggered notifications), `Shiny.Support.Repositories` |

### Linux

Linux notifications ship in a separate package, `Shiny.Notifications.Linux`. They are delivered via the freedesktop `org.freedesktop.Notifications` D-Bus service (GNOME, KDE, XFCE, etc.) and support the same `INotificationManager` API surface as the other platforms. Scheduled notifications are tracked **in-process only** — there is no OS-level scheduler like BGTaskScheduler or WorkManager, so the host process must be running for a scheduled notification to fire. Scheduled and repeating notifications are checked every 30 seconds, so expect up to ~30s of lateness. `IntervalTrigger.Interval` repeats every interval from the `Send` call; `IntervalTrigger.TimeOfDay` is local time and fires today if that time is still ahead, otherwise the next day (or next matching `DayOfWeek`). Clicking the notification or one of its actions raises `INotificationDelegate.OnEntry`. Channels are exposed but only a subset of freedesktop hints (urgency, category, image) are actually honoured by most daemons. Geofence triggers and time-sensitive flags are not applicable.

Register with `services.AddNotifications<TDelegate>();` from the `Shiny` namespace — the same call site as the other platforms.

## Setup

Register the notification services in your `MauiProgram.cs`:

```csharp
using Shiny;

// Without a delegate (fire-and-forget notifications)
services.AddNotifications();

// With a delegate to handle notification taps
services.AddNotifications<MyNotificationDelegate>();
```

On iOS, you can optionally pass an `IosConfiguration` to control authorization and presentation options:

```csharp
#if IOS || MACCATALYST
services.AddNotifications<MyNotificationDelegate>(new IosConfiguration(
    UNAuthorizationOptions: UNAuthorizationOptions.Alert | UNAuthorizationOptions.Badge | UNAuthorizationOptions.Sound,
    PresentationOptions: UNNotificationPresentationOptions.Banner | UNNotificationPresentationOptions.Badge | UNNotificationPresentationOptions.Sound
));
#endif
```

## Code Generation Instructions

When generating code that uses Shiny Notifications, follow these conventions:

1. **Always request access before sending notifications:**
   ```csharp
   var access = await notificationManager.RequestAccess();
   if (access != AccessState.Available)
   {
       // Handle denied permission
       return;
   }
   ```

2. **Use `AccessRequestFlags` when the notification uses triggers:**
   - `AccessRequestFlags.TimeSensitivity` for scheduled or repeating notifications.
   - `AccessRequestFlags.LocationAware` for geofence-triggered notifications.
   - Or use the `RequestRequiredAccess` extension method that infers flags from the notification object.

3. **A `Notification` must have a `Message` set** -- validation will throw otherwise.

4. **Only one trigger type per notification** -- you cannot mix `ScheduleDate`, `RepeatInterval`, and `Geofence` on the same notification.

5. **Implement `INotificationDelegate` for handling user taps:**
   ```csharp
   public class MyNotificationDelegate : INotificationDelegate
   {
       public async Task OnEntry(NotificationResponse response)
       {
           // response.Notification -- the original notification
           // response.ActionIdentifier -- which action button was pressed
           // response.Text -- text reply if action was TextReply type
       }
   }
   ```

6. **Create channels before sending notifications that reference them:**
   ```csharp
   notificationManager.AddChannel(new Channel
   {
       Identifier = "alerts",
       Importance = ChannelImportance.High,
       Sound = ChannelSound.High
   });
   ```

7. **Use the convenience `Send` extension for simple notifications:**
   ```csharp
   await notificationManager.Send("Title", "Message body");
   ```

8. **For platform-specific properties, use the native subclasses:**
   - Android: `AndroidNotification` and `AndroidChannel`
   - iOS: `AppleNotification` and `AppleChannel`

9. **Always inject `INotificationManager`** via constructor injection -- never create instances directly.

10. **Show an image with `ImageUri`** - an https URL, a `file://` URI or a local path. Never build
    `UNNotificationAttachment`s or `BigPictureStyle` by hand for this:
    ```csharp
    await notificationManager.Send(new Notification
    {
        Title = "Your order shipped",
        Message = "Arriving Thursday",
        ImageUri = "https://cdn.example.com/orders/1234.jpg",
        ScheduleDate = DateTimeOffset.Now.AddHours(1)
    });
    ```
    It is downloaded/copied when `Send` runs (so a scheduled notification needs no network when it fires, and shows the
    image as it was at send time). A failed download is logged and the notification still goes out without it. iOS/macOS
    attach it (JPEG/PNG/GIF/HEIC, max 10 MB), Android shows a big picture plus large icon (it replaces `UseBigTextStyle`),
    Windows uses it as the toast's hero image; Linux ignores it. The source file is never moved. For an image that needs
    auth, download it yourself and pass the local path. For push images see the `shiny-push` skill.

11. **Chat / messaging apps: set `Sender` to make a communication notification** - never build
    `INSendMessageIntent`, `MessagingStyle`, `Person` or conversation shortcuts by hand:
    ```csharp
    await notificationManager.Send(new Notification
    {
        Title = "Ada",                       // shown on platforms without communication notifications
        Message = "Lunch at noon?",          // the message text
        Thread = "team-chat",                // iOS thread / Android group (summary posted automatically)
        Sender = new NotificationPerson(
            Id: "user-42",                   // your stable user id
            DisplayName: "Ada Lovelace",
            AvatarUri: "https://cdn.example.com/u/42.png",   // https, file:// or local path - optional
            Handle: "ada@example.com",                       // optional, lets the OS match contacts / Focus
            HandleType: NotificationPersonHandleType.EmailAddress
        ),
        ConversationId = "team-chat",        // optional - defaults to Sender.Id (one-to-one)
        ConversationTitle = "Team",          // optional - group conversation
        Recipients = [new("user-7", "Bo"), new("user-9", "Cy")]   // optional - group members
    });
    ```
    - iOS 15+/Mac Catalyst/macOS 12+: donates an incoming `INSendMessageIntent` and updates the content from it (sender
      avatar, Focus allow-lists). The app **must** set `<ShinyNotificationsCommunication>true</ShinyNotificationsCommunication>`
      in the csproj (adds the `com.apple.developer.usernotifications.communication` entitlement - the provisioning profile
      needs the Communication Notifications capability) **and** add `NSUserActivityTypes` = [`INSendMessageIntent`] to
      Info.plist (the build warns when it's missing). Without them the notification still goes out, as an ordinary one,
      with a logged warning.
    - Android: `MessagingStyle` from the sender (avatar as `IconCompat`) plus a long-lived dynamic conversation shortcut
      (`SetShortcutId`), so it lands in the Conversations section. It takes the style over from `ImageUri`/`UseBigTextStyle`.
      Sending again with the **same `Id`** while it is on screen continues the conversation (earlier messages stay as
      history); a new `Id` is a separate notification (iOS always shows each message separately - group them with `Thread`).
      A `ChannelActionType.TextReply` reply is appended to the conversation and the notification stays up
      (`AndroidConfiguration.AppendRepliesToConversation`, default true); `MessagingUserDisplayName` (default "You")
      names the user's replies - set it from resources to localize.
    - `ConversationId`, `ConversationTitle` and `Recipients` without a `Sender` throw; so does a person without `Id` or `DisplayName`.
    - Windows/Linux ignore the conversation fields and show `Title`/`Message`.

12. **Android group summaries are automatic** - when two or more notifications on screen share a `Thread`, Shiny posts
    a summary (`SetGroupSummary(true)`, InboxStyle of the newest lines), updates it as they come and go, and removes it with
    the last one. Don't post your own summary. Configure or localize it with `AndroidConfiguration`:
    ```csharp
    #if ANDROID
    services.AddNotifications<MyNotificationDelegate>(new AndroidConfiguration
    {
        AutoGroupSummary = true,                          // false = opt out
        GroupSummaryTextFormat = "{0} new messages",      // {0} = count; localize from resources
        GroupSummaryMaxLines = 5,
        MessagingUserDisplayName = "You"
    });
    #endif
    ```
    A summary left behind after the user swipes every child away is removed on the next send/cancel in that thread.

13. **Android tap launch behaviour is app-wide** - `AndroidConfiguration.LaunchActivityFlags` (default
    `NewTask | ClearTask`, which cold-starts the app) and `LaunchActivityType` (default: the launcher activity) apply to
    every notification; an `AndroidNotification` overrides them only when it sets its own (both are null by default).
    A scheduled, repeating or geofence `AndroidNotification` persists its `LaunchActivityType` as the activity's Java
    class name (a `Type` can't be stored) and opens that activity when it fires.
    To resume the running app instead, make the activity `LaunchMode.SingleTop` and register
    `new AndroidConfiguration { LaunchActivityFlags = ActivityFlags.NewTask | ActivityFlags.ClearTop | ActivityFlags.SingleTop }`.

13. **Use `CancelScope` wisely when cancelling:**
    - `CancelScope.DisplayedOnly` -- clears only shown notifications.
    - `CancelScope.Pending` -- clears only scheduled/triggered notifications.
    - `CancelScope.All` -- clears everything (default).

14. **Delegate events beyond `OnEntry`** - every member but `OnEntry` has a default, so override only what you need:
    ```csharp
    public class MyNotificationDelegate(ILogger<MyNotificationDelegate> logger) : INotificationDelegate
    {
        public Task OnEntry(NotificationResponse response) => Task.CompletedTask;

        // delivered (also when OnPresenting hid it)
        public Task OnReceived(Notification notification) { logger.LogInformation("Delivered {Id}", notification.Id); return Task.CompletedTask; }

        // user swiped it away / clear all - never routed to OnEntry
        public Task OnDismissed(Notification notification) => Task.CompletedTask;

        // decide how it shows; Hidden = don't show (OnReceived still runs)
        public ValueTask<NotificationPresentation> OnPresenting(Notification notification, NotificationPresentation proposed)
            => ValueTask.FromResult(notification.Channel == "chat" && ChatPage.IsOpen
                ? NotificationPresentation.Hidden
                : proposed);

        // user blocked/allowed notifications (or an Android channel) in settings
        public Task OnAccessChanged(AccessState state) => Task.CompletedTask;
    }
    ```
    | Event | Android | iOS / Mac Catalyst / macOS | Windows | Linux |
    |---|---|---|---|---|
    | `OnReceived` | always (in a broadcast receiver - keep it short) | only while the app runs | immediate sends only | after the daemon shows it |
    | `OnPresenting` | every notification | foreground only | immediate sends only | immediate + in-process scheduled |
    | `OnDismissed` | always (delete intent; a timeout from `ExpiresAfter` is not a dismissal) | custom dismiss action (Shiny sets it on every category) | toasts shown by the running process | daemon close reason 2 |
    | `OnAccessChanged` | system broadcast (API 28) + app foreground, also when blocked channels change | when the app becomes active | once at app start | never |

    `NotificationPresentation` flags: `Banner`, `List`, `Sound`, `Badge`, `Default` (all), `Hidden` (0). Without `Sound` it
    is silent; without `Banner` there is no heads-up/popup (Apple: Passive level unless `InterruptionLevel` is set; Linux:
    low urgency - banner-less popups aren't possible); `Hidden` (on Windows: neither `Banner` nor `List`) skips showing.
    The proposal is `Notification.Presentation`, else `List | Badge` when `Silent`, else the platform default (Apple: the
    configured `PresentationOptions`).

15. **Launch response, settings and detailed access:**
    ```csharp
    // startup - navigate before the first page shows; OnEntry still runs as usual
    if (notificationManager.LaunchResponse is { } launch)
        await navigator.NavigateTo(launch.Notification.Payload["route"]);

    var status = await notificationManager.GetAccessStatus();   // NotificationAccessStatus
    if (status.ExactAlarms == false || status.BlockedChannels?.Contains("alarms") == true)
        await notificationManager.OpenSettings("alarms");          // channelId used on Android only
    ```
    - `LaunchResponse`: Android - set from the launching activity's intent. Apple - a **heuristic**: the first tap/action
      response before the app first becomes active or within 5 s of it, so a foreground banner tap in the first 5 s after a
      normal launch can be misread. Windows and Linux - always `null` (Windows has no toast tap handling at all).
    - `OpenSettings`: Android - the channel's settings (else the app's); iOS 15.4+/Catalyst - the notification settings
      URL (else app settings); macOS - the Notifications pane; Windows - `ms-settings:notifications` (channel ignored);
      Linux - returns `false`.
    - `GetAccessStatus()` fields are `null` where a platform has no such permission. Apple: `Alert`, `Sound`, `Badge`,
      `Provisional`, `CriticalAlert`, `TimeSensitive`, `CarPlay` (iOS). Android: `ExactAlarms`, `FullScreenIntent`,
      `DoNotDisturbAccess`, `BlockedChannels` (Shiny channel ids). Windows/Linux: `State` only.

16. **Delivered list and scoped cancel:**
    ```csharp
    var delivered = await notificationManager.GetDeliveredNotifications();   // IList<DeliveredNotification>
    foreach (var d in delivered)
        Console.WriteLine($"{d.Notification.Id} {d.Notification.Title} at {d.DeliveredAt}");

    await notificationManager.Cancel(42, CancelScope.DisplayedOnly);  // off the tray, repeating schedule continues
    await notificationManager.Cancel(42, CancelScope.Pending);        // stop the schedule, leave it on screen
    await notificationManager.Cancel(new[] { 1, 2, 3 });              // ids helper (scope defaults to All)
    var count = await notificationManager.Cancel(n => n.Channel == "chat", CancelScope.DisplayedOnly); // predicate helper
    ```
    Notifications another library posted (e.g. push) appear with only `Id`, `Title`, `Message` and `Channel`. Linux only
    knows what this process showed; Windows reads the action center history (group `shiny`).

17. **Content options** (all on base `Notification`):
    ```csharp
    await notificationManager.Send(new Notification
    {
        Title = "Build finished",
        Subtitle = "main - #1234",                 // moved here from AppleNotification
        Message = "All 412 tests passed",
        Silent = true,                             // list only: no sound, vibration or banner
        // Presentation = NotificationPresentation.List | NotificationPresentation.Sound,  // wins over Silent
        Sound = "chime.caf",                       // per-notification sound - IGNORED on Android (channel owns sound)
        ExpiresAfter = TimeSpan.FromMinutes(30),   // removed from the list after this
        ImageUri = "resource://build_ok",          // or https/file/path; or ImageData = bytes
    });
    ```
    - `Subtitle`: Apple subtitle, Android sub-text, the second Windows toast line; Linux appends it to the body.
    - `ExpiresAfter`: Android `SetTimeoutAfter`, Windows `ExpirationTime`, Linux expire timeout; **Apple best effort** -
      removed when the app is next active (plus a timer while it runs).
    - `Sound`: Apple - file in the bundle or Library/Sounds (critical variant when the notification is critical and
      authorized); Windows - `ms-appx:///` or `ms-winsoundevent:`; Linux - a file path or themed sound name.
    - `ImageData` (byte[]) is used when `ImageUri` isn't set; it is never persisted (the stored file is).
      `resource://<name>`: Android drawable, Apple bundle/asset catalog image (`NSImage.ImageNamed` on macOS), Windows
      file under `AppContext.BaseDirectory`; Linux doesn't support it (logged, sent without the image).

18. **Monthly / yearly repeats and bounded repeats:**
    ```csharp
    RepeatInterval = new IntervalTrigger
    {
        DayOfMonth = 1, TimeOfDay = TimeSpan.FromHours(9),     // monthly on the 1st, 9am local
        // Month = 4,                                         // + Month = yearly (Apr 1)
        StartAt = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero),  // nothing before this
        EndAt = DateTimeOffset.Now.AddYears(1)                // nothing after; leaves pending when done
    }
    ```
    - `DayOfMonth` needs `TimeOfDay`, can't combine with `DayOfWeek`/`Interval`; months without that day are skipped.
      `Month` needs `DayOfMonth`. `EndAt` must be in the future and after `StartAt`.
    - With `Interval`, `StartAt` is the first fire and every later one is a whole number of intervals after it.
    - `IntervalTrigger.GetNextOccurrence()` returns null once the trigger is finished (prefer it to `CalculateNextAlarm()`,
      which now throws after `EndAt`).
    - **Apple**: open-ended monthly/yearly use native repeating calendar triggers. Anything with `EndAt`, an anchored
      interval, or a calendar rule with a future `StartAt` is **occurrence expansion** - `IosConfiguration` /
      `MacConfiguration.MaxExpandedOccurrences` (default 16) one-shot requests (`<id>#<n>`), topped up at start, on
      becoming active, on foreground delivery and on tap. **If the app is never opened it stops after those**. iOS's
      64-pending-request limit is app-wide (logged when capped).
      ```csharp
      services.AddNotifications<MyNotificationDelegate>(new IosConfiguration { MaxExpandedOccurrences = 32 });
      ```
    - Windows schedules 30 occurrences ahead (now honouring StartAt/EndAt/monthly/yearly); Linux/Android compute the next
      occurrence each time.

19. **Geofence exit and expiry:**
    ```csharp
    Geofence = new GeofenceTrigger
    {
        Center = new Position(43.6532, -79.3832),
        Radius = Distance.FromMeters(200),
        NotifyOnEntry = false,                          // default true
        NotifyOnExit = true,                            // default false - at least one must be true
        ExpiresAt = DateTimeOffset.Now.AddDays(7),      // must be in the future
        Repeat = true
    }
    ```
    Android stops monitoring at `ExpiresAt` (checked when the geofence fires and at start/boot). iOS uses a
    `CLCircularRegion` with `NotifyOnEntry/NotifyOnExit`; expiry is **best effort** - removed when the app is next active,
    so it may still fire before that.

20. **Action icons and reply options:**
    ```csharp
    notificationManager.AddChannel(new Channel
    {
        Identifier = "chat",
        Actions =
        {
            new ChannelAction
            {
                Identifier = "reply", Title = "Reply", ActionType = ChannelActionType.TextReply,
                Icon = "arrowshape.turn.up.left",        // Android drawable / SF Symbol / "asset:<name>" / Windows image
                TextInputPlaceholder = "Message",        // iOS/macOS placeholder, Android label, Windows placeholder
                TextInputButtonTitle = "Send",           // iOS/macOS send button
                ReplyChoices = ["On my way", "Running late"],   // Android only (also Wear OS / Auto smart replies)
                AllowFreeFormInput = true                // Android: false = choices only (needs ReplyChoices)
            }
        }
    });
    ```
    Apple icons need iOS 15 / macOS 12. Linux ignores icons. Placeholder/button title default to `Title`.

21. **Android-only APIs** (inside `#if ANDROID`):
    ```csharp
    // progress bar + updates
    await notificationManager.Send(new AndroidNotification
    {
        Id = 7, Title = "Uploading", Message = "photo.jpg",
        Progress = new AndroidProgress(Max: 100, Current: 0),   // Indeterminate: true for a spinner bar
        OnlyAlertOnce = true, OnGoing = true
    });
    await notificationManager.UpdateProgress(7, current: 40);   // re-posted quietly; pending -> stored for when it fires

    // foreground service: keeps the app alive behind an ongoing notification
    await notificationManager.StartForeground(
        new AndroidNotification { Id = 8, Title = "Syncing", Message = "..." },
        Android.Content.PM.ForegroundService.TypeDataSync);
    notificationManager.StopForeground(removeNotification: true);

    // channel groups
    notificationManager.AddChannelGroup(new AndroidChannelGroup("work", "Work", "Work accounts"));
    notificationManager.AddChannel(new AndroidChannel
    {
        Identifier = "work-alerts", Group = "work", Importance = ChannelImportance.High,
        VibrationPattern = [0, 250, 250, 250],          // also turns vibration on
        LightColorResourceName = "notification_light",  // also turns the light on
        AudioUsage = Android.Media.AudioUsageKind.Alarm,
        RecreateOnChange = true                         // a changed sound/vibration/importance recreates the channel
    });
    ```
    - `StartForeground` **requires the app manifest** to declare the service with its type (Android 10+) and the matching
      `FOREGROUND_SERVICE` / `FOREGROUND_SERVICE_*` permission:
      ```xml
      <uses-permission android:name="android.permission.FOREGROUND_SERVICE" />
      <uses-permission android:name="android.permission.FOREGROUND_SERVICE_DATA_SYNC" />
      <application>
        <service android:name="com.shiny.notifications.ShinyNotificationForegroundService"
                 android:foregroundServiceType="dataSync"
                 android:exported="false" />
      </application>
      ```
      It checks the manifest first (service type covers the requested type, `FOREGROUND_SERVICE_*` permission per type,
      no `None` type on Android 14+) and throws `InvalidOperationException` with the reason when a check fails or Android
      refuses (e.g. a background start on Android 12+). It skips `OnPresenting`/`OnReceived`. Android 15 limits
      `dataSync`/`mediaProcessing` to 6 hours a day - Shiny stops the service on that timeout.
    - `FullScreenIntent = true` (alarm / incoming-call screens): the app **must declare**
      `<uses-permission android:name="android.permission.USE_FULL_SCREEN_INTENT" />`, and on Android 14+ request
      `AccessRequestFlags.FullScreenIntent` (opens the settings screen). Otherwise it posts as a normal heads-up (logged).
      The full-screen launch isn't reported as a tap - the activity gets the `ShinyFullScreenNotificationId` int extra
      (`AndroidNotificationProcessor.IntentFullScreenNotificationIdKey`).
    - `AccessRequestFlags.DoNotDisturbAccess` needs `<uses-permission android:name="android.permission.ACCESS_NOTIFICATION_POLICY" />`.
      Shiny never adds either permission for you. Both flags are requested by name only (not in `All`); `GetCurrentAccess`
      returns `Restricted` when they were asked for and aren't granted.
    - Other `AndroidNotification` additions: `UsesChronometer`, `ChronometerCountDown` (API 24+), `When`, `ShowWhen`,
      `Colorized`, `InboxLines`, `Visibility`, `Tag`, `LaunchAppOnTap` (false: tap runs `OnEntry` without opening the app),
      `ShortcutId` (ignored for `Sender` conversations), `AlarmMode` (`AndroidAlarmMode.Auto` / `Inexact` /
      `InexactAllowWhileIdle` / `Exact` / `ExactAllowWhileIdle` / `AlarmClock` - exact modes fall back to Auto without exact
      alarm access), `WakeDevice` (RTC_WAKEUP vs RTC), `MaxDeliveryDelay` (drop a late alarm). Style precedence:
      `Sender` > image > `InboxLines` > `UseBigTextStyle`.

22. **Apple-only content** (`AppleNotification`):
    ```csharp
    await notificationManager.Send(new AppleNotification
    {
        Title = "Tornado warning", Message = "Take shelter now",
        InterruptionLevel = UNNotificationInterruptionLevel.Critical2,  // ALWAYS the *2 members
        CriticalSoundVolume = 0.8f,                                     // 0-1, critical + authorized only
        ImageUri = "https://cdn.example.com/radar.png",
        HideThumbnail = false,
        ThumbnailClippingRect = new AppleClipRect(0, 0, 0.5, 0.5)      // unit rect
    });
    ```
    Use `Active2`, `Passive2`, `TimeSensitive2`, `Critical2` - the binding's original members carry wrong native values.
    `InterruptionLevel` overrides the channel mapping (Low = Passive, High = TimeSensitive, Critical = Critical, else
    Active). Critical needs the critical alerts entitlement and `UNAuthorizationOptions.CriticalAlert`; TimeSensitive its
    entitlement. `AppleNotification.Subtitle` is gone - use `Notification.Subtitle`. `Attachments` is not persisted.

## Namespace Ambiguities

- **`Notification`**: Both `Shiny.Notifications` and `Shiny.Push` define a `Notification` type. If both packages are referenced in the same project, do NOT add both namespaces as global usings. Use `Shiny.Notifications.Notification` FQN or a file-level `using Shiny.Notifications;` directive to disambiguate.

## Best Practices

- Always check the `AccessState` result before attempting to send notifications.
- Use channels to group notifications by category (e.g., "alerts", "reminders", "messages").
- The default channel (`Channel.Default`) always exists with `Identifier = "Notifications"` and `ChannelImportance.Low`.
- Do not remove the default channel -- the library will throw an `InvalidOperationException`.
- Set `ChannelAction.RequiresUnlock = true` (or `ChannelAction.Create(id, title, type, requiresUnlock: true)`) for any action with a real-world effect ("Open Garage", "Disarm") - otherwise it runs straight from the lock screen. It combines with any `ChannelActionType`; do not use `OpenApp` just to force an unlock. Honoured on iOS/Mac Catalyst/macOS and Android 12+ (API 31); older Android runs the action without prompting, and Windows/Linux ignore it.
- Set `BadgeCount` only on immediate notifications (not triggered ones) -- validation will fail otherwise.
- Use `IntervalTrigger` with either `Interval` (raw TimeSpan) or `TimeOfDay` (daily/weekly recurring), never both. `TimeOfDay` is **local** time (the device time zone, DST-aware) and fires today if that time is still ahead, otherwise the next day or next matching `DayOfWeek` - on every platform. A repeating `Interval` must be at least 1 minute on iOS/Mac Catalyst/macOS (`Send` throws otherwise); Windows rounds it up to 1 minute.
- Windows has no repeating toast: Shiny schedules the next 30 occurrences of a repeating notification and tops them up each time the app starts, so a short `Interval` runs out if the app is not opened.
- Android sets scheduled/repeating notification alarms again after a reboot (Shiny declares `RECEIVE_BOOT_COMPLETED` and listens for `BOOT_COMPLETED`), every time the app starts (a force-stop or revoking "Alarms & reminders" drops them too) and when exact alarm access is granted; ones that came due meanwhile are shown then.
- Sending a notification with an `Id` that is already scheduled replaces it on every platform - the earlier schedule, alarm or geofence no longer fires.
- Geofence notifications are iOS and Android only - `Send` throws `NotSupportedException` on Mac Catalyst, macOS and Windows.
- Windows does not deliver toast taps or actions to `INotificationDelegate.OnEntry` (and `LaunchResponse` is always null there). Linux does, through the daemon's `ActionInvoked` signal: a body click arrives with `ActionIdentifier == null`, a button with its action identifier (text replies are not supported there).
- For geofence notifications, ensure `Center` and `Radius` are both set on `GeofenceTrigger`.
- On Android, create a drawable resource named `notification` for the default small icon, or set `SmallIconResourceName` on `AndroidNotification`.
- Prefer the `RequestRequiredAccess` extension method to automatically determine needed permission flags from a `Notification` object.
- Use `Payload` dictionary on `Notification` to pass custom data that you can read back in your `INotificationDelegate.OnEntry`.

## AI Tool Integration (Shiny.Notifications.Extensions.AI)

The optional `Shiny.Notifications.Extensions.AI` package exposes `INotificationManager` as **reminder-framed** `Microsoft.Extensions.AI` tool functions (`AIFunction`s) for LLM agents. You opt-in exactly which operations the model can see — a read/write allow-list you control on behalf of the agent (**not** an OS permission prompt; the platform notification permission must already be granted). Read-only by default; write is opt-in. AOT-compatible (hand-built schemas, `JsonNode` results — no reflection).

```csharp
using Shiny.Notifications;
using Shiny.Notifications.Extensions.AI;

builder.Services.AddNotifications();                             // registers INotificationManager
builder.Services.AddNotificationAITools(tools => tools
    .AddReminders(ReminderAICapabilities.ReadWrite, channel: "reminders")   // channel is optional
);

// resolve the bundle and pass the tools to any IChatClient
var tools = sp.GetRequiredService<NotificationAITools>().Tools;
var response = await chatClient.GetResponseAsync(
    messages,
    new ChatOptions { Tools = [.. tools] }
);
```

Key types:
- `AddNotificationAITools(Action<INotificationAIToolBuilder>)` — DI extension; throws if nothing is added.
- `INotificationAIToolBuilder` — `AddReminders(ReminderAICapabilities, string? channel = null)`. The channel (if supplied) must already be registered via `AddChannel`.
- `ReminderAICapabilities` `[Flags]` — `None`, `Read` (default), `Write`, `ReadWrite`.
- `NotificationAITools` — resolve from DI; `.Tools` is `IReadOnlyList<AITool>`.

Generated tools (only for opted-in capabilities): `list_reminders` (pending/scheduled), `create_reminder` (omit both `scheduleFor`/`repeatDailyAt` to send now, `scheduleFor` for a one-time reminder, `repeatDailyAt` "HH:mm" for a daily one), `cancel_reminder` (by id). `scheduleFor` and `repeatDailyAt` are mutually exclusive; dates are ISO-8601.

> The AI tools assume permissions are already granted — they do **not** trigger the platform permission UI (needs a foreground activity). Call `INotificationManager.RequestAccess(...)` from the app before invoking the agent.

> Combine with the app's own functions: `Shiny.AppFunctions.Extensions.AI` (`AddAppFunctionAITools`, see the **shiny-appfunctions** skill) exposes the `[AppFunction]`s Siri and Gemini call as tools in the same `*AITools` bundle shape - concatenate the `.Tools` lists into one `ChatOptions.Tools`.

## Reference Files

- [API Reference](reference/api-reference.md)
