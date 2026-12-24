# core-notifications-push

## Items

| Scan item | Status | Files | What changed / why skipped |
|---|---|---|---|
| T1 #3 Android empty GrantResults | fixed | `src/Shiny.Core/Platforms/Android/AndroidPlatform.cs`, `PermissionRequestResult.cs` | `RequestPermissions` turns an empty (interrupted) result into "all requested permissions denied", so `IsSuccess()`/`RequestAccess` no longer report `Available`. `IsSuccess()` itself is unchanged, so a request for zero permissions still succeeds. `IsGranted` is bounds-safe |
| T2 #25 ThermalMonitorImpl disposes the shared PowerManager | fixed (unreleased, no note) | `src/Shiny.Core/Platforms/Android/ThermalMonitorImpl.cs`, `AndroidPlatform.Extensions.cs` | `State` and `StopListening` no longer dispose the PowerManager (Java.Interop gives every caller the same cached peer). Unsubscribing removes the native listener. `GetSystemServiceValue` no longer disposes the service either (same bug, used by `BatteryImpl.EnergySaverStatus`) |
| T3 Notifications: Apple/macOS ScheduleDate floating | fixed | `src/Shiny.Notifications/Platforms/Apple/NotificationManager.cs`, `Platforms/MacOS/NotificationManager.cs` | The calendar trigger is built from UTC components, with `TimeZone = GMT` and a Gregorian `Calendar`, so it fires at the absolute instant (also correct on non-Gregorian device calendars) |
| T3 RemoteConfigurationProvider waitForRemoteLoad / intermediate Build | fixed | `src/Shiny.Extensions.Configuration/Infrastructure/RemoteConfigurationProvider.cs`, `ConfigurationBuilderExtensions.cs`, new `Infrastructure/DeferredConfiguration.cs` | The provider now serves the payload itself (parsed with `JsonStreamConfigurationProvider`'s flattening) from the cache file at Load and after every remote load (`OnReload`), so values are visible when `Build()` returns. `AddRemoteWithCacheFile` no longer adds a JSON file provider or calls `builder.Build()`. `RemoteConfig.CurrentConfiguration` is the `ConfigurationManager` itself when the builder is one (MAUI, the generic host); otherwise it is a lazily built snapshot of the earlier sources, built only if `getData` reads it |
| T3 AndroidLifecycleExecutor ON_PAUSE | fixed | `src/Shiny.Core/Platforms/Android/Hosting/AndroidLifecycleExecutor.cs` | It observes `ProcessLifecycleOwner`. It now maps ON_START to foreground and ON_STOP to background (was ON_RESUME/ON_PAUSE), so a permission dialog or split screen no longer raises background → foreground. Foreground moved to ON_START too, otherwise returning from a dialog would raise a second foreground with no background in between |
| T4 Android negative scheduled ids | fixed | `src/Shiny.Notifications/Platforms/Android/AndroidNotificationProcessor.cs` | `ProcessAlarm` accepted only `id > 0`. It now accepts any id except 0 |
| T4 Windows one-shot scheduled stay pending | fixed | `src/Shiny.Notifications/Platforms/Windows/NotificationManager.cs` | `GetPendingNotifications` and `Start` drop non-repeating notifications whose `ScheduleDate` has passed (Windows shows them without telling the app). The image is kept for the toast still in the action center |
| T4 Browser push Dictionary<string,string> | fixed | `src/Shiny.Push/Platforms/Net/Browser/BrowserPushManager.cs`, `tests/Shiny.TrimTests/PushTests.cs`, `tests/Shiny.Push.Tests/BrowserPushDataTests.cs` | `[JSInvokable] OnPushReceived/OnNotificationClicked` take a `JsonElement`, read by hand: strings as they are, other values as JSON text, nulls dropped. No reflection binding and no source-gen context is needed, because nothing is deserialized into a type. Added a trim scenario (clicked push with number/bool/object values) |
| T4 AndroidPushNotification.SendDefault on data-only | fixed | `src/Shiny.Push/Platforms/Android/AndroidPushNotification.cs` | `CreateBuilder` now always sets the tap intent (with the data) and the default small icon, so a builder made from a data message can be posted. `SendDefault`/`SendDefaultAsync` post nothing for a data-only message instead of throwing "no valid small icon" |
| T4 Windows push UnRegister no-op without channel | fixed | `src/Shiny.Push/Platforms/Windows/PushManager.cs` | With no open channel (startup reopen failed or still running) but a stored token, `UnRegister` still unregisters the provider, clears the tokens and raises `OnUnRegistered` |
| T4 Android `/raw/x.mp3` sound path | skipped (finding wrong) | - | `GetSoundResourceUri` trims the leading `/` and the extension, which gives `raw/x`. `Resources.GetIdentifier` accepts the `type/entry` form (AssetManager2 `ExtractResourceName` splits it), so `/raw/x.mp3` resolves to the raw resource `x` |
| T4 ShinyBroadcastReceiver Finish skipped | fixed | `src/Shiny.Core/Platforms/Android/ShinyBroadcastReceiver.cs` | try/catch/finally around the awaited `OnReceiveAsync`. A synchronous throw from a non-async override, or a throwing logger, no longer skips `PendingResult.Finish()` |
| T4 IsPluggedIn NotCharging | fixed | `src/Shiny.Core/Power/BatteryExtensions.cs`, `tests/Shiny.Tests/BatteryExtensionsTests.cs` | `NotCharging` (on external power but holding: Android charge limit, macOS optimized charging) now counts as plugged in. This affects the Jobs `RequiresCharging` / battery-not-low constraints |
| T4 Browser battery/connectivity Changed doesn't start | fixed | `src/Shiny.Core/Platforms/Net/Browser/BatteryManager.cs`, `ConnectivityManager.cs`, `tests/Shiny.TrimTests/CoreConnectivityTests.cs` | `Changed` has explicit accessors and `add` calls `EnsureStarted()`, as the class remarks promised. Added a trim scenario that only subscribes |
| T4 AndroidBiometrics early cancel lost | fixed (mod. conf. on the root cause) | `src/Shiny.Biometrics/Platforms/Android/AndroidBiometrics.cs` | The cancellation callback completes the task itself (`TrySetCanceled`) as well as calling `CancelAuthentication`. The main-thread action skips showing a prompt once the token is already cancelled. A cancel that lands before BiometricPrompt really starts gets no ERROR_CANCELED callback from the framework, which left `Authenticate` hanging |
| T4 AppleAgeSignals unsupported reported as eligible | fixed | `src/Shiny.AgeSignals/Infrastructure/AgeSignalMapper.cs` (new `FromAppleEligibilityError`), `Platforms/Apple/AppleAgeSignals.cs`, `tests/Shiny.AgeSignals.Tests/MapperTests.cs` | An `unsupported` eligibility error returns `AgeSignalsEligibility.NotSupported` (`IsSupported=false`) instead of `IsSupported=true`. Declined stays supported with a null answer, and other errors still throw |

| Follow-up (coordinator): Push shared NotificationManager disposals, same class as #25 | fixed | `src/Shiny.Push/Platforms/Android/AndroidPushNotification.cs` (`Notify`), `src/Shiny.Push/Platforms/Android/PushManager.cs` (`TryCreateConfiguredChannel`) | Both no longer dispose the cached `NotificationManager` peer, which is shared with every other caller (Shiny.Notifications included) |

Left for the locations agent: `src/Shiny.Locations.Push/Platforms/Android/LocationPushManager.cs:192` also disposes a shared system-service peer.

## Release notes

#### Core
- type=fix platform=Android: A permission request that Android interrupted (or that overlapped another request) came back empty and was reported as granted; it is now reported as denied.
- type=fix platform=Android: App background/foreground events now follow the process going out of / into view (ON_STOP / ON_START), so a permission dialog or split screen no longer raises a background event.
- type=fix platform=Android: A Shiny broadcast receiver that threw synchronously never called `Finish()`, so the broadcast was held until the OS killed the process. It now always finishes.
- type=fix: `IsPluggedIn()` treated `BatteryState.NotCharging` (on external power but holding at a charge limit) as unplugged, so charging-constrained jobs didn't run. It now counts as plugged in.
- type=fix platform=Blazor: Subscribing to `IBattery.Changed` or `IConnectivity.Changed` without first reading a property never started the browser listener, so no change was ever raised. Subscribing now starts it.

#### Configuration
- type=fix: `AddRemoteWithCacheFile(..., waitForRemoteLoad: true)` now makes the fetched values readable as soon as `Build()` returns. Before, they appeared only after a later file-watcher reload. It also no longer builds (and leaks) every earlier configuration source partway through.

#### Notifications
- type=fix platform=iOS: A notification scheduled with `ScheduleDate` fired at the same wall-clock time in whatever time zone the device was in. It now fires at the exact instant scheduled (also on macOS and Mac Catalyst).
- type=fix platform=Android: Scheduled notifications with a negative id were never shown when their alarm fired; they are now.
- type=fix platform=Windows: One-shot scheduled notifications stayed in `GetPendingNotifications()` after they were shown; they are now removed once their time has passed.

#### Push Notifications
- type=fix platform=Blazor: A Web Push whose data object held numbers, booleans or nested objects failed to reach `OnReceived` / `OnEntry`. Strings now arrive as they are and other values as their JSON text.
- type=fix platform=Android: `AndroidPushNotification.SendDefault` / `SendDefaultAsync` threw on a data-only message. They now post nothing for one, and `CreateBuilder()` always includes the tap intent and default small icon, so it can be used to show a data message.
- type=fix platform=Android: Showing a push with `AndroidPushNotification.Notify` / `SendDefault`, or creating the configured default channel at startup, disposed Android's shared `NotificationManager`. Other code using it (e.g. Shiny.Notifications) could then fail with `ObjectDisposedException`. It is no longer disposed.
- type=fix platform=Windows: `UnRegister()` did nothing when the push channel hadn't been reopened in this run (e.g. offline at startup). It now still unregisters the provider, clears the tokens and raises `OnUnRegistered`.

#### Biometrics
- type=fix platform=Android: Cancelling `Authenticate` right after starting it could leave the call waiting forever. It now ends at once with `OperationCanceledException`.

#### Age Signals
- type=fix platform=iOS: `GetEligibility()` reported `IsSupported = true` when Declared Age Range answered "unsupported"; it now returns `AgeSignalsEligibility.NotSupported`.

(ThermalMonitorImpl, T2 #25, is unreleased 7.4.0 work, so it gets no note.)

## Docs changes needed

- `client/core/` (the remote configuration page or section): with `waitForRemoteLoad`, values are readable when `Build()` returns, and each later remote load raises the configuration reload token. `RemoteConfig.CurrentConfiguration` is the `ConfigurationManager` (MAUI / generic host) or the sources added before the call. There is no longer a separate JSON file provider for the cache file.
- `client/core/` (lifecycle / Android hooks, if documented): Android `IApplicationLifecycle.OnForeground/OnBackground` follow `ProcessLifecycleOwner` ON_START / ON_STOP.
- `client/core/` (battery): `IsPluggedIn()` includes `NotCharging`.
- `client/push/` (Android customization): `SendDefault`/`SendDefaultAsync` post nothing for data-only messages; use `CreateBuilder()` + `Notify` for those.
- `client/agesignals/`: `GetEligibility()` returns `IsSupported = false` when Apple answers unsupported.

## Build / test results

- `dotnet test tests/Shiny.Tests`: 132 passed (adds BatteryExtensionsTests and RemoteConfigurationTests; the test project now references Shiny.Extensions.Configuration)
- `dotnet test tests/Shiny.Push.Tests`: 20 passed (adds BrowserPushDataTests); rerun after the follow-up: 20 passed
- Follow-up: `dotnet build src/Shiny.Push/Shiny.Push.csproj -f net11.0-android` exited 0, no IL warnings
- `dotnet test tests/Shiny.AgeSignals.Tests`: 74 passed (3 new eligibility-error tests)
- `dotnet test tests/Shiny.Notifications.Tests`: 68 passed. `dotnet test tests/Shiny.Biometrics.Tests`: 62 passed
- `tests/Shiny.TrimTests/run.sh`: 17/17 passed, trimmed (2 new scenarios: clicked push with non-string data, and subscribing to connectivity Changed alone)
- `dotnet build -p:EnableWindowsTargeting=true` exited 0 with no IL2xxx/IL3xxx warnings for: Shiny.Core (net11.0, -android), Shiny.Extensions.Configuration (-android, -ios), Shiny.Notifications (-android, -ios, -maccatalyst, -macos, -windows10.0.19041.0), Shiny.Push (net11.0, -android, -windows10.0.19041.0), Shiny.Biometrics (-android), Shiny.AgeSignals (-ios, -macos)
- Not run: device tests (per brief). The Android lifecycle, thermal, biometrics-cancel, Apple calendar-trigger and Windows changes are verified by build only
