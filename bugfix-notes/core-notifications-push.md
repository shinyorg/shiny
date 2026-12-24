# Bug-fix round 2: core-notifications-push

Worktree base: `c79a626a` (the branch started at `ab3899f5`, so it was fast-forwarded to `c79a626a` first).
Scope: every row of `~/Desktop/shiny-scan2/core-notifications-push.md`, plus the browser push row from
`~/Desktop/shiny-scan2/hosting-build-browser.md`.

## 1. Items

The scan's table has 39 rows (its header says 40). All 39 are fixed. "Unreleased" means the code came after `v7.3.2`.

| # | Scan item | Status | Files | What changed / note |
|---|---|---|---|---|
| 1 | high: `IntervalTrigger.TimeProvider` serialized, so stored repeating notifications are deleted | fixed | `Shiny.Notifications/IntervalTrigger.cs`, test `NotificationSerializationTests.cs` | `[JsonIgnore]`; a stored trigger uses `TimeProvider.System`. New tests round-trip through the real `ShinyNotificationsJsonContext` |
| 2 | high: `AndroidNotification.LaunchActivityType` (`System.Type`) throws when persisted | fixed | `Android/AndroidNotification.cs`, `Android/AndroidNotificationManager.cs` | The `Type` is `[JsonIgnore]`. Its setter records the Java class name (`Java.Lang.Class.FromType(t).Name`) in an internal `[JsonInclude] LaunchActivityClassName`, which is persisted. `CreateLaunchPendingIntent` opens a stored notification with `Intent.SetClassName`. Trim-safe, no public API change |
| 3 | high: `AddPush()` registers `PushManager` 2-3× on Android | fixed | `Shiny.Push/ServiceCollectionExtensions.cs` | Android `AddPush()` → `AddPush(new FirebaseConfig())` only when no config is registered. `AddPush(config)` uses `RemoveAll<FirebaseConfig>` and registers `PushManager` only if `IPushManager` isn't registered. `AddPush<T>(config)` no longer goes through `AddPush<T>()`. Other platforms have the same `HasService` guard |
| 4 | high: Windows DisplayCatalog version is a packed UInt64 | fixed | `AppStore/Infrastructure/StoreVersion.cs`, `Windows/WindowsAppStore.cs`, tests | New `StoreVersion.TryParseMsix` decodes the 16-bit fields and still accepts dotted versions |
| 5 | high: ANH `SetTags` skips the installation events and wipes templates | fixed | `AzureNotificationHubsPushProvider.cs` | `RunInstallEvents(install)` runs before `CreateOrUpdateInstallationAsync` on every tag change |
| 6 | medium, regression: `RemoteConfig.CurrentConfiguration` doesn't include the cached payload | fixed (unreleased, no note) | `RemoteConfigurationProvider.cs`, `DeferredConfiguration.cs`, `RemoteConfig.cs`, tests | `getData` gets `config with { CurrentConfiguration = … }`: the earlier configuration chained (not disposed) with a snapshot of the provider's current data (the cache file or the last load) on top. Built lazily and disposed after `getData`. Tests cover `ConfigurationBuilder` and `ConfigurationManager` |
| 7 | medium, regression: Windows `UnRegister` races the startup `RequestAccess` | fixed (unreleased, no note) | `Push/Platforms/Windows/PushManager.cs` | `RequestAccess`, the startup reopen and `UnRegister` share a `SemaphoreSlim`. The startup reopen returns without registering if the device was unregistered while it waited |
| 8 | medium: Android tap intent is implicit, so another Shiny app can receive it | fixed | `Android/AndroidPushNotification.cs` | `intent.SetPackage(PackageName)` |
| 9 | medium: builder action vs `FirebaseConfig.IntentAction` mismatch | fixed | same | Action is `ClickAction ?? Config.IntentAction ?? ShinyPushIntents.NotificationClickAction` |
| 10 | medium: null channel with the default config | fixed | same | `GetChannelId` tries, in order and only if the channel exists: the message channel, `DefaultChannel`, the manifest `default_notification_channel_id`, then FCM's `fcm_fallback_notification_channel` (created when missing, labelled from Firebase's string resource) |
| 11 | medium: Windows `RequestAccess` stacks channel handlers | fixed | Windows `PushManager.cs` | The previous channel's handler is unhooked. The channel is not `Close`d, because it is the same channel and closing it would invalidate it |
| 12 | medium: Android token refresh during `UnRegister` re-registers | fixed | Android `PushManager.cs` | A `volatile bool unregistering` flag is set for the whole of `UnRegister`. The `NewToken` handler skips while it is set |
| 13 | medium: Apple/macOS push doesn't complete non-push notifications | fixed | Apple + macOS `PushManager.cs` | For a non-push trigger, Push calls `completionHandler` only when it is the only `INotificationHandler` (Shiny.Notifications not installed): foreground shows List+Banner, and the tap completes |
| 14 | medium: web push click broadcast before a window exists; `openWindow('/')`; listener only after `RequestAccess` | fixed | `wwwroot/push.js`, `wwwroot/push-sw.js`, `Browser/BrowserPushManager.cs`, trim test | `BrowserPushManager` is now an `IShinyStartupTask`. For an already-subscribed browser, `Start()` calls the new `attach()`, which hooks the listener, saves `{appUrl: document.baseURI, vapidPublicKey}` to Cache Storage, delivers a pending click and returns the current subscription (renewal → `OnSubscriptionChanged`). The SW stores each click (with `clickId`) in Cache Storage before focusing and posting, or opens the stored app URL (its `<base href>`) instead of `/`. The page raises each `clickId` once and ignores clicks older than 5 minutes. This also covers the hosting-build-browser push row |
| 15 | medium: Android re-sending an id keeps the old alarm | fixed | Android `NotificationManager.cs` | An explicit id cancels the stored notification's alarm/geofence (new `CancelScheduled`) and removes it from the repository first |
| 16 | medium: alarms only re-armed after reboot | fixed | Android `NotificationManager.cs`, `ShinyNotificationBroadcastReceiver.cs`, `AndroidNotificationProcessor.cs` | `NotificationManager` is now an `IShinyStartupTask` that calls `ProcessPending()` (setting an existing alarm replaces it, and due ones show). The receiver also listens for `SCHEDULE_EXACT_ALARM_PERMISSION_STATE_CHANGED` |
| 17 | medium: `NextTriggerDate!` NRE for a one-shot time-interval trigger | fixed | Apple + macOS `ApplePlatformExtensions.cs`, Apple + macOS `NotificationManager.cs` | `RepeatInterval` is set only when `Repeats`, and `ScheduleDate` only when the date isn't nil. `OnDidReceiveNotificationResponse` now has try/catch/finally, so `completionHandler` always runs |
| 18 | medium: Wearables lists the local node as the watch | fixed | Wearables Android `WearableManager.cs` | `GetStatus` filters `GetLocalNodeId()` out of both lists |
| 19 | medium: CallDirectory iOS write with no background task (0xdead10cc) | fixed | `CallDirectoryStore.cs` | On iOS, `Write` holds a once-only `BeginBackgroundTask` for the transaction |
| 20 | low, regression (doc): skill says `SendDefaultAsync` for a data-only image push | fixed (doc only, no note) | `skills/shiny-push/SKILL.md` | The example now builds a data-only message from `CreateBuilderAsync()` + `Notify` |
| 21 | low, regression: Windows `GetNotification` skips `RemoveDelivered` | fixed (unreleased, no note) | Windows `NotificationManager.cs` | Calls `RemoveDelivered()` first |
| 22 | low: Windows notification images grow without bound | fixed | Windows `NotificationManager.cs`, `NotificationImages.cs`, tests | `Start()` prunes images whose id is neither pending nor in the toast history (group `shiny`). If the history can't be read, nothing is deleted. New `NotificationImages.DeleteExcept` |
| 23 | low: `using` on shared SharedPreferences / NSUserDefaults peers | fixed | Configuration Android/Apple providers | The shared peers are no longer disposed (the editor and `ToDictionary()` result still are) |
| 24 | low (mod. conf.): Windows battery `ReportUpdated` add/remove on different RCWs | fixed | `Core/Platforms/Windows/BatteryImpl.cs` | The `AggregateBattery` instance used for `+=` is kept in a field and used for `-=` |
| 25 | low: Windows `Idle` → `Full`; `Level` -1 / unclamped | fixed | same | `Idle` is `Full` at ≥ 99%, otherwise `NotCharging` (`IsPluggedIn` still true). `Level` is clamped to 0-1 and reports 1.0 with no battery |
| 26 | low: Linux battery found by `BAT*` name only | fixed | `Core/Platforms/Net/Linux/BatteryImpl.cs`, tests | Picks a supply with `type == Battery` and `scope != Device`, preferring `BAT*` names |
| 27 | low: Linux notification timer re-entry | fixed | `Shiny.Notifications.Linux/NotificationManager.cs` | `Interlocked` guard, so a tick is skipped while the previous one is still running |
| 28 | low: macOS version checks 15/16 should be 12/13 | fixed | macOS `NotificationManager.cs`, macOS `ApplePlatformExtensions.cs` | `InterruptionLevel` from macOS 12; `RelevanceScore`/`FilterCriteria` from macOS 13 |
| 29 | low (mod. conf.): Mac Catalyst geofence notification shows immediately | fixed | Apple `NotificationManager.cs` | Catalyst `Send` throws `NotSupportedException` for a geofence, as macOS and Windows do. The build's CA1416 confirms `UNLocationNotificationTrigger` is iOS-only |
| 30 | low (mod. conf.): `pushsubscriptionchange` gives up when `oldSubscription` is null | fixed | `push-sw.js` | Uses `event.newSubscription`, otherwise the old options, otherwise resubscribes with the VAPID key the page saved. A page that wasn't open picks up the renewal at its next start through `attach()` |
| 31 | low: unknown `not.Icon` gives small icon 0 | fixed | `AndroidPushNotification.cs` | Falls back to the `notification` drawable, then the app icon |
| 32 | low: Apple `OnNewToken` runs before the tokens are stored | fixed | Apple + macOS `PushManager.cs` | Tokens are stored first, then the delegates run |
| 33 | low: Apple `UnRegister` has no guard and no semaphore | fixed | Apple + macOS `PushManager.cs` | Takes the semaphore and returns when not registered. `OnUnRegistered` runs only with a real token, after the tokens are cleared |
| 34 | low (mod. conf.): Apple foreground alert + content-available push raises `OnReceived` twice | fixed | Apple + macOS `PushManager.cs` | Whichever of willPresent / didReceiveRemoteNotification comes second within 10 s is not raised again, keyed on a fingerprint of the payload. Two byte-identical pushes within 10 s would also merge (accepted trade-off) |
| 35 | low: `LinuxCommand.Open` reports success once `xdg-open` starts | fixed | `AppStore/Platforms/Net/LinuxCommand.cs` | Drains both pipes and waits up to 10 s for exit: exit code 0 is true, 3/4 are false. If it is still running after 10 s, a handler took the URI: returns true and disposes the process later |
| 36 | low: `LinuxAppStore` caches `None` after a failure | fixed | `LinuxAppStore.cs` | Only a format that was found is cached |
| 37 | low: CallScreening catch throws when the host isn't initialized | fixed | `ShinyCallScreeningService.cs` | Logs only `if (Host.IsInitialized)` |
| 38 | low (mod. conf.): `DataMapItem.FromDataItem` on a raw item crashes the process | fixed | Wearables Android `WearableManager.cs` | `TryGetMap` (logs and skips) in both `OnDataChanged` and `GetItems` |
| 39 | low: a failing wearable delegate still acks | fixed | Wearables Android `WearableManager.cs`, `WearableDelegates.cs`, tests | New `WearableDelegates.RunAll` returns false if any delegate threw. The item is deleted (the sender's receipt) only on success. Unacknowledged transfers/files from other nodes are delivered again at the next `Start()`, with a per-process de-dup against the live event |

No row was skipped. Rows marked "(mod. conf.)" were fixed only where I'm confident of the platform behaviour. Nothing was verified on a device.

## 2. Release notes

#### Local Notifications
- type=fix: A repeating notification (`RepeatInterval`) could not be read back from storage, so Shiny deleted it: on Android it never fired again once the app process had ended (or after a reboot), tapping it didn't reach `OnEntry`, and on Windows the repeats stopped after the first 30. Repeating notifications are now stored and read back correctly.
- type=fix platform=Android: Scheduling, repeating or geofencing an `AndroidNotification` that set `LaunchActivityType` threw and set no alarm. The activity is now stored by its Java class name and opened when the notification fires.
- type=fix platform=Android: Sending a notification again with the same `Id` now replaces the earlier one. Before, its alarm or geofence still fired later as well, as iOS and Windows already avoided.
- type=fix platform=Android: Scheduled and repeating notifications are armed again every time the app starts and when exact alarm access is granted. Before this, only a reboot did it, so a force-stop or turning "Alarms & reminders" off stopped them until the next reboot.
- type=fix platform=iOS: Tapping a local notification that app code or another library had scheduled with a one-shot `UNTimeIntervalNotificationTrigger` crashed the app. It now reaches `OnEntry`, and the system completion handler always runs.
- type=fix platform=macOS: Channel importance (time-sensitive and critical interruption levels) now applies from macOS 12, and `RelevanceScore` / `FilterCriteria` from macOS 13. Before, they only applied on macOS 15/26 and later.
- type=fix platform=MacCatalyst: A geofence notification showed at once because Mac Catalyst has no location trigger. `Send` now throws `NotSupportedException`, as it does on macOS and Windows.
- type=fix platform=Windows: Images of delivered notifications are removed from app data once the toast has left the action center. Before, the image folder only ever grew.
- type=fix platform=Linux: A notification daemon that took longer than a scheduler tick to answer could make a scheduled notification show twice.

#### Push Notifications
- type=fix platform=Android: `AddPush<TDelegate>()` (and the `FirebaseConfig` and Azure Notification Hubs overloads) registered the push manager two or three times, so startup registration ran concurrently and `OnEntry` fired twice per notification tap. It is now registered once, and the last `FirebaseConfig` passed wins.
- type=fix platform=Android: Notifications built by `CreateBuilder` / `SendDefault` now: open only this app on tap (before, with two Shiny apps installed, a tap could open the other app); use a custom `FirebaseConfig.IntentAction`, so `OnEntry` fires; fall back to a channel that exists (`DefaultChannel`, the manifest default, or FCM's fallback channel) instead of being dropped; and fall back to the default small icon when the message names an icon the app doesn't have.
- type=fix platform=Android: A token refresh that arrived while `UnRegister` was running could register the device again with the provider.
- type=fix platform=iOS: In an app using Shiny.Push without Shiny.Notifications, local notifications it posted were never shown in the foreground and their taps never completed. Both now work.
- type=fix platform=iOS: `IPushManager.RegistrationToken` is up to date inside `OnNewToken`. `UnRegister` when not registered no longer calls `OnUnRegistered` with a null token, and it no longer overlaps `RequestAccess`.
- type=fix platform=iOS: A foreground push with an alert and `content-available: 1` raised `OnReceived` twice.
- type=fix platform=Windows: A WNS push could be dispatched twice after `RequestAccess` was called more than once in a session.
- type=fix: Blazor Web Push: pushes and notification clicks reach `IPushDelegate` from startup (with `UseShiny()`) for a browser that subscribed in an earlier session. Before, they only arrived after `RequestAccess` was called again in that session.
- type=fix: Blazor Web Push: a click on a notification with no tab open now raises `OnEntry`, and it opens the app at its own base path (e.g. `/myapp/`) instead of the site root.
- type=fix: Blazor Web Push: an expired subscription is renewed even when the browser gives no old subscription (Chrome usually doesn't), and the renewal reaches `OnNewToken`.
- type=fix: Azure Notification Hubs: tag changes (`SetTags`, `AddTag`, `RemoveTag`, `ClearTags`) now run `BeforeSendInstallation` / `IPushInstallationEvent`. Before, they replaced the installation without them, wiping templates and extra tags.

#### Configuration
- type=fix platform=Android: Writing a preference from a background thread could crash the app while the preference change listener was reloading (the shared preferences object was disposed under it). Same on iOS with `NSUserDefaults`.

#### Core & Hosting
- type=fix platform=Windows: `IBattery.Level` is now 0.0-1.0, and 1.0 on a machine with no battery (it reported -1). A battery on mains power but held below full by a charge limit now reports `NotCharging` rather than `Full`. `IBattery.Changed` subscriptions are added and removed on the same battery object.
- type=fix platform=Linux: Batteries whose sysfs name doesn't start with `BAT` (Apple Silicon under Asahi, ARM boards, `CMB0`) are now found, so a battery-powered device no longer reports `Level` 1.0 on AC power. Peripheral batteries are ignored.

#### App Store
- type=fix platform=Windows: `GetCurrent()` returned null for every Microsoft Store app, because DisplayCatalog reports versions as packed numbers. It now reports the Store version, so update checks work.
- type=fix platform=Linux: `OpenStore` / `RequestReview` now return false when nothing handles `appstream://` links. Also, a single slow `flatpak`/`snap` lookup no longer makes `GetCurrent()` return null for the rest of the session.

#### Wearables
- type=fix platform=Android: A phone with no watch could report itself as a paired watch with the app installed.
- type=fix platform=Android: A companion writing a non-DataMap item under `/shiny` crashed the phone app. Also, a transfer or file that an `IWearableDelegate` failed on was still acknowledged to the sender: it is now kept and delivered again on the next app start.

#### Call Directory
- type=fix platform=iOS: Backgrounding the app during a large `ReplaceAll` could get it killed (0xdead10cc) while it held the list's file lock. The write now runs under a background task.
- type=fix platform=Android: Call screening could stall each call for Telecom's 5-second timeout when the Shiny host wasn't initialized.

Unreleased, no note: rows 6, 7, 20 and 21.

## 3. Docs changes needed

- `client/push/index.mdx` (or `setup.mdx`), Blazor section: say that with `UseShiny()` a previously subscribed browser listens from startup, including the click that opened the app. A click with no tab open opens the app's `<base href>`. Subscription renewals reach `OnNewToken`. For a custom service worker that `importScripts` `push-sw.js`, note that the page and worker share state through a `shiny-push` Cache Storage cache.
- `client/push/images.mdx`, Android section: the foreground sample should use `SendDefaultAsync` only when `push.Notification != null`, and build data-only messages from `CreateBuilderAsync()` + `Notify` (same as the skill).
- `client/push/native.mdx` or `platform.md`, Android: the channel fallback order (message → `DefaultChannel` → manifest `default_notification_channel_id` → FCM fallback channel). `FirebaseConfig.IntentAction` is used for the tap intent. Call one `AddPush` overload; repeated calls no longer double-register.
- `client/push/azure.mdx`: `BeforeSendInstallation` / `IPushInstallationEvent` run on every tag change as well as on registration.
- `client/notifications/scheduling.md`: Android re-arms alarms at every app start and when exact alarm access is granted (not only after a reboot). Sending an existing `Id` replaces it on every platform. Geofence notifications are iOS/Android only (Mac Catalyst now throws).
- `client/notifications/platform.md`, Android: a scheduled `AndroidNotification.LaunchActivityType` is stored as the Java class name.
- `client/configuration/remote.mdx`: `RemoteConfig.CurrentConfiguration` inside `getData` includes the last remote payload (the cache file or the previous load) on top of the earlier sources, e.g. for sending a cached ETag. Only needed if the page documents `CurrentConfiguration`.
- `client/core/device-monitoring.mdx`: `IBattery.Level` is 0-1 everywhere (1.0 with no battery). Windows reports `NotCharging` for a battery held below full on mains. Linux finds the battery by sysfs type.

## 4. Build / test results

- `dotnet test tests/Shiny.Tests`: 138 passed. Covers the new remote-config cached-payload tests (ConfigurationBuilder and ConfigurationManager) and the Linux battery tests.
- `dotnet test tests/Shiny.Notifications.Tests`: 72 passed. Covers the new JSON round-trip tests through `ShinyNotificationsJsonContext` and the `DeleteExcept` tests.
- `dotnet test tests/Shiny.AppStore.Tests`: 25 passed (MSIX version tests).
- `dotnet test tests/Shiny.Wearables.Tests`: 51 passed (`RunAll` tests).
- `dotnet test tests/Shiny.Push.Tests`: 20 passed.
- `dotnet test tests/Shiny.Mobile.CallDirectory.Tests`: 44 passed.
- `tests/Shiny.TrimTests/run.sh Push`: 3/3 passed trimmed, including the new "attaching at startup reports a renewed subscription and a click" scenario.
- `dotnet build` on every TFM, all succeeded with no `IL2xxx`/`IL3xxx` warnings:
  - `Shiny.Core`, `Shiny.Extensions.Configuration`, `Shiny.Notifications`, `Shiny.Notifications.Linux`, `Shiny.Push` (net11.0, android, ios, maccatalyst, macos, tvos), `Shiny.Push.AzureNotificationHubs`, `Shiny.AppStore`, `Shiny.Wearables` and `Shiny.Mobile.CallDirectory`.
  - The first Push build failed on tvOS (`IIosLifecycle.INotificationHandler` doesn't exist there). After guarding it with `#if !TVOS`, it rebuilds cleanly.
  - Windows: `-f net11.0-windows10.0.19041.0 -p:EnableWindowsTargeting=true` for Core, Notifications, Push, Push.AzureNotificationHubs and AppStore all succeeded. None of my changed Windows files has a warning.
- Not run: device tests, real-browser runs of the service worker, and Windows/Linux/Android/iOS runtime checks. The platform rows were checked by reading the code against the platform APIs only.
