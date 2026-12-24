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
- Windows does not deliver toast taps or actions to `INotificationDelegate.OnEntry`. Linux does, through the daemon's `ActionInvoked` signal: a body click arrives with `ActionIdentifier == null`, a button with its action identifier (text replies are not supported there).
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
