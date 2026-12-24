# ble-client — bug-fix round 2

Worktree branch `worktree-agent-a3a3c6cc2c3f16084`, based on `c79a626a`. Last release tag: `v7.3.2`.

## Items

| # | scan item | status | files | what changed / why |
|---|---|---|---|---|
| 1 | Linux L2CAP: `OnCompleted` disposes subscription → `cts.Cancel()` ends the receive pump | fixed | `Shiny.BluetoothLE.Linux/Peripheral_L2Cap.cs` | The connect token no longer drives the channel: the pump runs on its own `channelCts`, cancelled only by the channel's dispose; a `handedOff` guard (as on Android) stops the subscription's dispose from touching a delivered channel. A read cut short by the channel's own dispose completes the stream instead of erroring. |
| 2 | Beacons Android: foreground service stops with the task | fixed | `Shiny.Beacons/Platforms/Android/AndroidBeaconMonitoringManager.cs` | `StartService(..., stopWithTask: false)`. |
| 3 | Windows: connect-time `GattDeviceService`s never disposed | fixed | `Shiny.BluetoothLE/Platforms/Windows/Peripheral.cs` | The services fetched to bring the link up are disposed straight away. |
| 4 | Beacons skill manifest missing `BLUETOOTH_CONNECT`; `neverForLocation` filters beacons | fixed (a) / partially (b) | `skills/shiny-beacons/SKILL.md`, `readme.md`, `Platforms/Android/AndroidBeaconAccess.cs` (new), `BleScanBeaconRangingManager.cs`, `AndroidBeaconMonitoringManager.cs` | Skill now declares SCAN (no `neverForLocation`, with a warning why) + CONNECT + `ACCESS_FINE_LOCATION`. Library: ranging and monitoring `RequestAccess()` request `ACCESS_FINE_LOCATION` on Android 12+ **only when the app declares it** (new `#if ANDROID` ctor `BleScanBeaconRangingManager(IBleManager, BeaconRangingOptions, AndroidPlatform)` - additive). `samples/Sample.Maui` manifest left unchanged: it already declares `BLUETOOTH_CONNECT`, has no beacon pages, and its generic BLE scan page needs `neverForLocation`. Eddystone scanner not changed (it doesn't request fine location). Behaviour under a `connectedDevice` FGS with location-derived scans in the background not verified on hardware. |
| 5 | BeaconScanFeed restarts the native scan on every join/leave (Android 5 starts / 30 s throttle) | fixed | `Shiny.Beacons/Platforms/Shared/BeaconScanFeed.cs`, `tests/Shiny.Beacons.Tests/SharedBeaconScanTests.cs` | Widening (a consumer needs more) restarts immediately; narrowing waits 10 s (`NarrowDelay`) so the wider scan keeps serving everyone; all starts are rate limited to 4 per 30 s (`MaxStartsPerWindow`/`StartWindow`) via `TimeProvider` timers. Stopping at zero consumers is immediate. Tests: page opened 6× → one restart; 5th fresh start waits for the window. **unreleased, no note** |
| 6 | Linux `CancelConnection(); Connect()` race (watch removed, stale Disconnected) | fixed | `Shiny.BluetoothLE.Linux/Peripheral.cs` | Connection epoch: `CancelConnection` stops the watch and reports `Disconnecting` synchronously; `Connect` reports `Connecting` synchronously; a background task whose epoch has moved on reports nothing. **unreleased, no note** |
| 7 | Linux notify: per-subscriber `StartNotify`/`StopNotify` | fixed | `Shiny.BluetoothLE.Linux/Peripheral.cs` | One shared session per normalized characteristic (`Publish().RefCount()`), re-created per connection (`WhenStatusChanged → Switch`) so a subscriber kept across a reconnect resubscribes; `StopNotify` skipped when the link is already gone. |
| 8 | Beacons Android: `IsStarted` read stale on back-to-back Stop/Start | fixed | `AndroidBeaconMonitoringManager.cs` | Manager tracks `serviceWanted` / `startRequested`; queued `OnStart` doesn't scan when no longer wanted; queued `OnStop` re-requests the service (and keeps the scan) when monitoring was asked for again meanwhile; stop intent is sent when a start is still pending. |
| 9 | Beacons Android: `Start()` skips `base.Start()` | fixed | `AndroidBeaconMonitoringManager.cs` | `base.Start()` brings the scan up in-process too; the FGS start stays best effort. |
| 10 | Beacons Apple: `StopAllMonitoring` leaves CLMonitor conditions | fixed | `Platforms/Apple/BeaconMonitoringManager.cs` | Removes every `MonitoredIdentifiers` condition on the main queue before disposing the monitor. |
| 11 | Android: every ACL/bond/name broadcast mints a `Peripheral` and fires `IBleDelegate` | fixed | `Platforms/Android/BleManager.cs` | `GetPeripheralForBroadcast`: only a device already wrapped (dictionary or held evicted wrapper) or an LE-only (`BluetoothDeviceType.Le`) device is processed. |
| 12 | Android `PairingRequest` throws while bond already `Bonding` | fixed | `Platforms/Android/Peripheral_Pairing.cs` | `CreateBond()==false` with state `Bonding` waits for `BOND_STATE_CHANGED`; with state `Bonded` responds true; anything else still throws. |
| 13 | Linux `StopDiscovery` fire-and-forget vs immediate restart | fixed | `Shiny.BluetoothLE.Linux/BleManager.cs` | `StopDiscovery` and `SetDiscoveryFilter`+`StartDiscovery` go through one ordered chain; the session is disposed (stop queued) before its `activeScan` slot frees, so the next scan's start queues behind it. **unreleased, no note** |
| 14 | Linux L2CAP: dispose before delivery leaks the connected socket | fixed | `Peripheral_L2Cap.cs` | After the blocking connect, a disposed subscription closes the handle instead of handing it to a dead observer. |
| 15 | Browser notifier key only lower-cased vs JS `toUuid` | fixed | `Platforms/Net/Browser/BrowserPeripheral.cs`, `BrowserUuid.cs` (new) | Key and notification filter use `BrowserUuid.Normalize` (port of `toUuid`). **unreleased, no note** |
| 16 | Android: sync `EmitConnectionState` vs queued binder emissions | fixed | `Platforms/Android/Peripheral.cs` | `EmitConnectionStateNow` (CancelConnection, DoConnect, adapter-off) bumps an epoch; queued emissions from before it are dropped. **unreleased, no note** |
| 17 | Android/Apple/macOS: evicted wrapper reconnected without scan isn't re-added | fixed | `Platforms/{Android,Apple,MacOS}/BleManager.cs` + `Peripheral.cs` | `Connect` calls `manager.Track(this)`, putting the wrapper back in the dictionary. **unreleased, no note** (eviction cache is new since 7.3.2) |
| 18 | Apple CLMonitor `initialFires` populated after replay can arrive | fixed | `BeaconMonitoringManager.cs` | Replaced with `seenEvents`, recorded in the event handler: the first event per identifier since open that isn't for a just-added condition is the replay. |
| 19 | Apple `EnsureSession` race | fixed | `BeaconMonitoringManager.cs` | Lock around create; invalidate under the same lock. |
| 20 | `CLLocationBeaconMonitoringManager.RequestState` hangs | fixed | `CLLocationBeaconMonitoringManager.cs` | Also completes on `MonitoringFailed` (exception), answers `Unknown` after 10 s, disposes registration and unhooks handlers. |
| 21 | Windows caches re-written after concurrent release | fixed | `Platforms/Windows/Peripheral.cs`, `Peripheral_Characteristics.cs` | `cacheGeneration` bumped on every clear; a lookup that awaited across a clear doesn't cache (service is still tracked for disposal). |
| 22 | Android `ShinyBleBroadcastReceiver` exported with no filter | fixed | `ShinyBleBroadcastReceiver.cs`, `Platforms/Android/BleManager.cs` | Manifest attribute `Exported = false`; runtime registration not exported (all its actions are protected system broadcasts, which Android delivers to non-exported receivers). |
| H1 | (hosting-build-browser) Browser shared notifier not reset on disconnect | fixed | `BrowserPeripheral.cs`, `wwwroot/ble.js` | Shared stream is `status → Connected ? notifier : Empty → Switch`, so each connection starts its own browser subscription; ble.js clears a device's `notifyHandlers` on `gattserverdisconnected` / `disconnect`; `stopNotifications` skipped once the link is gone (and after the peripheral is disposed). **unreleased, no note** |
| H2 | (hosting-build-browser) Short UUID fix only in JS — `GetService("180D")` / `GetDescriptor("2902")` | fixed | `BrowserPeripheral.cs`, `BrowserUuid.cs` | Lookups compare through `BrowserUuid.AreEqual`. |

## Release notes

#### BluetoothLE
- type=fix platform=Linux: An L2CAP channel opened as a client no longer ends right after its first frame - `DataReceived` kept completing as soon as the channel was delivered, so streams, file transfers and hubs over L2CAP read end-of-stream immediately.
- type=fix platform=Linux: A cancelled or timed-out `OpenL2CapChannel` no longer leaks the connected L2CAP socket.
- type=fix platform=Linux: Several subscribers to the same characteristic's notifications now share one BlueZ notify session - a second subscriber used to fail with `org.bluez.Error.InProgress`, and either one leaving silenced the other; a subscription kept across a reconnect resubscribes.
- type=fix platform=Windows: `CancelConnection()` now releases the link - the GATT services fetched while connecting were never disposed, so the device stayed connected until the garbage collector ran, and each reconnect leaked another set.
- type=fix platform=Windows: A service or characteristic lookup racing a disconnect no longer re-caches an object from the released connection, which made later operations throw `ObjectDisposedException`.
- type=fix platform=Android: Headphones, cars and other classic Bluetooth devices connecting or disconnecting no longer fire `IBleDelegate.OnPeripheralStateChanged` or fill the peripheral cache - only devices the app already knows, or LE-only devices, are reported.
- type=fix platform=Android: `PairingRequest()` now waits for a bond the system already started (e.g. after an encrypted read) instead of failing with "Could not create bond".
- type=fix platform=Android: The BLE broadcast receiver is no longer exported, so other apps can't send it a spoofed device.
- type=fix platform=Blazor: `GetService("180D")` and `GetDescriptor(..., "2902")` now accept short UUIDs - they compared against the full 128-bit UUIDs the browser reports and threw "not found".

#### Beacons
- type=fix platform=Android: Beacon monitoring keeps running after the app is swiped away - the foreground service stopped with the task and took the scan with it while the regions stayed stored.
- type=fix platform=Android: Monitoring comes back up when the app is relaunched in the background (push, job, broadcast) - the scan now also starts in-process, because Android 12+ refuses the foreground service start there.
- type=fix platform=Android: `StopAllMonitoring()` followed straight away by `StartMonitoring()` (or the reverse) no longer leaves a stored region with no scan, or a foreground service notification with no regions.
- type=fix platform=Android: Ranging and monitoring `RequestAccess()` now request `ACCESS_FINE_LOCATION` on Android 12+ when the app declares it; the documented manifest adds the required `BLUETOOTH_CONNECT` and drops `neverForLocation`, which makes Android filter beacons out of the scan.
- type=fix platform=iOS: `StopAllMonitoring()` now removes the CLMonitor conditions - the OS kept monitoring them, waking the app for regions it no longer had and counting them against the condition limit.
- type=fix platform=iOS: A condition's state replayed on a cold start is no longer occasionally reported as a real Entered/Exited transition.
- type=fix platform=iOS: Concurrent `Start` / `StartMonitoring` calls no longer create a second `CLServiceSession` that stayed alive after `StopAllMonitoring()`.
- type=fix platform=iOS: `RequestState()` on iOS 17 and below no longer hangs forever when monitoring is unavailable or denied - it fails on a monitoring error and answers `Unknown` after 10 seconds.

(Unreleased 7.4.0 fixes - scan feed throttling, Linux reconnect race, Linux discovery ordering, browser notifier key/reconnect, Android emit ordering, evicted-wrapper tracking - get no note.)

## Docs changes

- `src/content/docs/client/beacons/` (getting-started / Android permissions section): replace the Android manifest with the one now in `skills/shiny-beacons/SKILL.md` (BLUETOOTH_SCAN without `neverForLocation`, BLUETOOTH_CONNECT, ACCESS_FINE_LOCATION) and say why; mention that `RequestAccess()` requests fine location on Android 12+ when declared, that monitoring survives swipe-away, and (where the shared scan is described) the 10 s narrowing delay / rate limit under Android's 5 starts per 30 s.
- `src/content/docs/client/ble/` Blazor page: short UUIDs work for `GetService` / `GetDescriptor` too (if the page lists the limitation).

## Build / test results

- `dotnet build src/Shiny.Beacons/Shiny.Beacons.csproj --no-incremental` (net11.0, -android, -ios, -maccatalyst, -macos; builds Shiny.BluetoothLE for the same TFMs): 0 errors, no IL2xxx/IL3xxx. Only pre-existing CS86xx/CA14xx warnings.
- `dotnet build src/Shiny.Beacons/Shiny.Beacons.csproj -p:EnableWindowsTargeting=true -f net11.0-windows10.0.19041.0`: 0 errors (one pre-existing CS8602 at Windows/Peripheral.cs:186, unchanged line).
- `dotnet build src/Shiny.BluetoothLE.Linux`: 0 errors, 0 warnings.
- `dotnet test tests/Shiny.Beacons.Tests`: 92/92 passed (2 new: `RangingPageOpenedRepeatedly_DoesNotExceedTheStartBudget`, `Starts_AreRateLimited`; 2 updated for the narrowing delay).
- `dotnet test` Shiny.BluetoothLE.Common.Tests 117/117, McuMgr.Tests 33/33, AccessorySetup.Tests 34/34.
- `tests/Shiny.TrimTests/run.sh`: final full run 22/22 passed. Earlier full run was 21/22 before a final fix (the new reconnect scenario hit `ObjectDisposedException` disposing a notify subscription after the peripheral - fixed in the library with an `IsDisposed` check); `run.sh BLE` after it: 7/7 passed, including new "notify subscription kept across a reconnect resubscribes" and "GetService and GetDescriptor accept short UUIDs"; the shared-notification scenario now mixes "180D" and the full UUID.
- Not verified on hardware: BlueZ (notify sharing, discovery ordering, L2CAP), Android throttling / FGS restart / non-exported receiver delivery, Windows link teardown, CLMonitor.
