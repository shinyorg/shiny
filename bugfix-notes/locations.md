# Bug-fix round: locations

## 1. Items

| Item | Status | Files | What changed / why skipped |
|---|---|---|---|
| T1 #4: Android background location requested together with fine/coarse | fixed | `Shiny.Gps/Platforms/Android/AbstractGpsManager.cs` | `RequestAccess` removes `ACCESS_BACKGROUND_LOCATION` from the first request and asks for it on its own afterwards, only once coarse is granted. `GetCurrentStatus` still checks it. |
| T1 #6: ShinyGpsService / GeofenceBroadcastReceiver / MotionActivityBroadcastReceiver exported | fixed | `ShinyGpsService.cs`, `GeofenceBroadcastReceiver.cs`, `MotionActivityBroadcastReceiver.cs` | `Exported = false`. I checked that every PendingIntent and service start is explicit: `AndroidPlatform.CreateIntent<T>` / `StartService(Type)` build `new Intent(ctx, typeof(T))`. A PendingIntent runs with the app's identity, so Play Services can still deliver to a component that isn't exported. None of these components has an intent filter. |
| T1 #7 (NEW): `LocationPushManager.WriteConfig` crashes the startup task | fixed, unreleased, no note | `Shiny.Locations.Push/Platforms/iOS/LocationPushManager.cs` | The `Start()` write goes through `TryWriteConfig`, which catches and logs. On failure it is retried on `UIApplication.ProtectedDataDidBecomeAvailable` and on every return to the foreground until it succeeds, and only while still registered. Explicit calls (`Register`, `UpdateReplyHeaders`) still throw to the caller. |
| T2 #26 (NEW): `GpsReadingReceived` raised off the main thread | fixed, unreleased, no note | `AbstractGpsManager.cs` | Restores the 6adb26a5 behaviour: the event is raised synchronously in the location callback, which runs on the main looper (both providers register with `Looper.MainLooper` / `MainExecutor`). Only the delegates are queued. |
| T2 #27 (NEW): unbounded per-reading delegate chain | fixed, unreleased, no note | new `Shiny.Gps/Infrastructure/BoundedSerialQueue.cs`, `AbstractGpsManager.cs`, `ShinyGpsService.cs` | Delegates run one at a time, in order, from a queue capped at 1000 waiting readings. When it is full the oldest waiting reading is dropped and a warning is logged. 1000 is well above any realistic `MaxBatchDelay` batch, and the limit is documented in the skill. `ShinyGpsService` no longer runs delegates (see the startup-race row), so there is a single queue. |
| T2 #28 (NEW): VisitDetector, DwellTime = 0 drops the arrival after a departure | fixed, unreleased, no note | `Shiny.Gps/Infrastructure/VisitDetector.cs`, `Platforms/Android/VisitManager.cs` | `Process` now returns `IReadOnlyList<LocationVisit>` (an internal type): first the departure, then the arrival at the new place. `VisitManager` uses `SelectMany`. |
| T2 #29 (NEW): VisitDetector averages raw longitudes | fixed, unreleased, no note | `VisitDetector.cs` | The running mean uses the shortest signed longitude difference and normalises the result to [-180, 180), so a cluster that straddles ±180° keeps its centre at 180° instead of near 0°. |
| T2 #30 (NEW): app and extension share `queue.jsonl` with no coordination | fixed, unreleased, no note | `Infrastructure/LocationQueryStore.cs`, `LocationPushWire.cs`, `buildTransitive/swift/ShinyLocationPushCore.swift` | Both sides take an exclusive `flock` on `queue.lock`. Swift blocks on it. C# uses a `FileShare.None` FileStream, which .NET implements as `flock(LOCK_EX\|LOCK_NB)`, retrying for up to 2 s; on timeout Drain throws, the manager logs, and nothing is lost. Each record goes out as a single write (O_APPEND on the Swift side), and a writer that finds the file not ending in `\n` starts with a newline, so a torn line is skipped on its own. The cross-process lock is proven by a Swift contract test. |
| T3: Android LiveActivityManager is memory-only and ignores `dismissAt` | fixed | `Shiny.Mobile.LiveActivities/Platforms/Android/LiveActivityManager.cs` | Activities are saved to SharedPreferences (`id -> notificationId\|kind`) and reloaded on first use, keeping only those whose notification is still active; `nextNotificationId` moves past the restored ids. A future `dismissAt` becomes `Notification.Builder.SetTimeoutAfter`. `End` without content now keeps what is on screen: the active notification is rebuilt with `RecoverBuilder` as non-ongoing. It used to cancel it, against the interface docs ("Omit to keep what is on screen"). |
| T3: Calendar `create_event` without calendarId bypasses per-calendar policy | fixed | `Shiny.Calendar.Extensions.AI/Internal/WriteFunctions.cs` | Omitting `calendarId` now requires `Policy.AppliesToAll(Create)` instead of only the global flag. |
| T3: Apple `GeofenceManager.StopAllMonitoring` leaves CLMonitor conditions | fixed | `Shiny.Geofencing/Platforms/Apple/GeofenceManager.cs` | Clears the repository, removes every `MonitoredIdentifiers` condition on the main queue, then destroys the monitor. |
| T3: `CLLocationGpsManager` leaves `CurrentSettings` set when restart fails | fixed | `Shiny.Gps/Platforms/Apple/CLLocationGpsManager.cs` | `CurrentSettings = null` when permission is no longer Always, and when the restart throws. |
| T3: Android startup race (double OnReading) + orphaned service | fixed | `AbstractGpsManager.cs`, `ShinyGpsService.cs` | Delegates always run from the manager. The service only keeps the process in the foreground and no longer subscribes to `GpsReadingReceived`, so no reading can be delivered twice while it starts or stops. If `RequestLocationUpdates` throws after the service was started for this call, the service is stopped and the error rethrown. |
| T4: Apple HeadingAccuracy = VerticalAccuracy; timestamps rounded to seconds | fixed | `Shiny.Gps/Platforms/Apple/PlatformExtensions.cs`, `GpsManager.cs` | `HeadingAccuracy` comes from `CLLocation.CourseAccuracy`; timestamps keep milliseconds (new `NSDate.ToTimestamp()`). Applies to both `CLLocationGpsManager` and the `CLLocationUpdater` `GpsManager`. |
| T4: Android `GetLastReading` throws with no provider; hard-coded 1 s interval | fixed | `Shiny.Gps/Platforms/Android/LocationServicesGpsManager.cs` | Returns null when `GetBestProvider` returns null; both `RequestLocationUpdates` paths use `request.IntervalMillis`. |
| T4: AI location tools accept NaN; rhumb-line bearing described as great-circle | fixed | `Shiny.Locations.Extensions.AI/Internal/ReadFunctions.cs` | Non-finite lat/lng/speed are rejected. `get_distance_to` returns the initial great-circle bearing, computed locally; `Position.GetCompassBearingTo` in Core is unchanged. |
| T4: UsStates Alaska polygon self-intersects | fixed | `Shiny.Geofencing.Regions.DocumentDb/NorthAmerica/Data/UsStates.cs` | Redrew the panhandle as coast going SE (Yakutat, Cape Spencer, Sitka, Cape Muzon, Portland Canal mouth) and back NW along the border (Hyder, White Pass, Mt Fairweather, Mt St Elias), using well-known landmark coordinates. Tested as a simple ring that contains Juneau and Anchorage. |
| T4: UsStates Hawaii missing islands | partially | `UsStates.cs` | The other islands are skipped: a region holds one `GeoPolygon` (`BuildRegion`, `Boundary_Are_Closed_Rings` test), so adding them needs a MultiPolygon data shape, plus island outlines I can't source reliably here. The existing Big Island ring also crossed itself; I replaced it with a simple ring through known coastal points (Upolu Pt, Hilo, Cape Kumukahi, Ka Lae, Kailua-Kona, Kawaihae…), tested to contain Mauna Kea. |
| T4: Geofence ids compare case-insensitively but the store doesn't | fixed | `Shiny.Geofencing/GeofenceExtensions.cs` | `TryStartMonitoring` compares with `StringComparison.Ordinal`, matching the repository. Before, `"home"` vs an existing `"Home"` stopped nothing and then added a duplicate, or with `replaceIfExists: false` added nothing. |
| T4: App Function AI tools pass `IsForeground: true` against their docs | fixed (docs) | `Shiny.AppFunctions.Extensions.AI/ServiceCollectionExtensions.cs` | The behaviour is deliberate and documented everywhere else: the code comment, `AppFunctionContext.IsForeground` docs, the skill and the API reference all say AI calls are foreground. Only the `AddAppFunctionAITools` XML remark said "not in the foreground", so the remark was corrected. No behaviour change. |
| Extra (lead): Android `LocationPushManager.IsLocationEnabled` disposes the shared LocationManager | fixed, unreleased, no note | `Shiny.Locations.Push/Platforms/Android/LocationPushManager.cs` | Dropped the `using`. Java interop returns the same managed peer for the context's singleton service, and `LocationServicesGpsManager` keeps one. **Note for the Core owner:** `AndroidPlatform.GetSystemServiceValue` (`Shiny.Core/Platforms/Android/AndroidPlatform.Extensions.cs:29`) has the same `using var` pattern and wasn't touched. |

### Found but not fixed (outside my items)
`UsStates.cs` has other self-intersecting rings: Idaho, Mississippi, Nebraska, Oregon, Tennessee, Virginia. `CanadianProvinces.cs` has two: Quebec and Newfoundland and Labrador. Found with a segment-crossing check; the new test only covers AK and HI.

## 2. Release notes

#### Locations
- type=fix platform=Android: `RequestAccess` with a background GPS request (`GpsBackgroundMode.Standard`) asked for background location in the same request as foreground location, which Android 11+ rejects outright without a dialog. It now asks for foreground location first, then background location on its own.
- type=fix platform=Android: `ShinyGpsService`, the geofence receiver and the motion activity receiver were exported, so any installed app could stop Realtime tracking or fake geofence and motion events. They are now private to the app.
- type=fix platform=Android: a Realtime GPS listener could deliver a reading to `IGpsDelegate` twice while its foreground service started. If starting location updates failed, the foreground service (and its notification) was left running. Each reading now reaches the delegates exactly once, and a failed start stops the service.
- type=fix platform=Android: `GetLastReading` on the non-Google Play (`LocationManager`) provider threw when no location provider was enabled; it now returns null. That provider also ignored `AndroidGpsRequest.IntervalMillis` and always used 1 second; it now uses the requested interval.
- type=fix platform=iOS: after a relaunch, a background GPS listener that could not restart (for example, always permission was revoked) still showed as listening, and `StartListener` threw. The listener is now cleared.
- type=fix platform=iOS: `GpsReading.HeadingAccuracy` reported the vertical accuracy; it now reports the course accuracy. Reading timestamps were rounded to whole seconds; they now keep milliseconds.
- type=fix platform=iOS: `IGeofenceManager.StopAllMonitoring` left the geofence conditions registered with iOS, which kept relaunching the app for them. Every condition is now removed.
- type=fix: `TryStartMonitoring` matched geofence identifiers case-insensitively, while the geofence manager treats them as case-sensitive. With `"Home"` monitored, calling it for `"home"` added a duplicate region (or, with `replaceIfExists: false`, added nothing). Identifiers are now compared case-sensitively.
- type=fix: the location AI tools accepted `NaN`/infinite coordinates and speeds. `get_distance_to` returned a rhumb-line bearing described as great-circle; it now returns the initial great-circle bearing.
- type=fix: the built-in North America region data had a self-intersecting Alaska boundary around the panhandle, so containment tests there gave wrong answers. The Hawaii boundary also crossed itself; both have been redrawn. Hawaii still covers only the island of Hawaii.

#### Live Activities
- type=fix platform=Android: activities were only kept in memory, so after the app's process was killed, `Update` and `End` couldn't find an activity whose notification was still showing, and it stayed stuck. Activities are now restored. `End` also ignored a future `dismissAt` (it now removes the notification at that time) and removed the notification when called without content (it now keeps what is on screen as an ended notification, as documented).

#### Calendar Store
- type=fix: the `create_event` AI tool without a `calendarId` was allowed whenever create was granted globally, even when a per-calendar entry took create away. The device default calendar could be one of those restricted calendars. Omitting `calendarId` now requires create to apply to every calendar.

(The App Functions item is a doc-comment correction only: no note.)

## 3. Docs changes needed (docs repo)

- `client/locations/gps.mdx`:
  - Android permissions: `RequestAccess` asks for background location in a second step after foreground; Android 11+ sends the user to settings for "Allow all the time".
  - Android threading: `GpsReadingReceived` is raised on the main thread, before the delegates run.
  - Batching section (~line 303): the delegate backlog is capped at 1000 waiting readings, and the oldest waiting reading is dropped past that. Keep `OnReading` fast.
- `client/locations/geofencing.mdx` (~line 140, `TryStartMonitoring`): identifiers are case-sensitive.
- `client/locations/ai-tools.mdx` line 55: "compass bearing" → "initial great-circle bearing".
- `client/locations/region-geofencing.mdx` (if it lists dataset limits): Hawaii covers only the island of Hawaii.
- `client/liveactivities/index.mdx`: Android `End` semantics:
  - a future `dismissAt` removes the notification at that time;
  - no `content` keeps what is on screen;
  - activities survive process death.
- `client/calendarstore/ai-tools.mdx` lines 95-96: omitting `calendarId` needs create on every calendar (global grant, not taken away by any per-calendar entry), not just "granted globally".
- Location Push: nothing user-facing.

## 4. Build / test results

- `dotnet test tests/Shiny.Locations.Tests`: passed, 120/120 (new: `BoundedSerialQueueTests`, `LocationAIToolTests`, and VisitDetector tests for zero dwell and the antimeridian).
- `dotnet test tests/Shiny.Locations.Push.Tests`: passed, 68/68. New: torn-line append (C# and Swift), drain waits for the lock, drain gives up on a stuck lock without losing records, and Swift append blocking while C# holds the lock (Swift harness compiled with swiftc).
- `dotnet test tests/Shiny.Calendar.Tests`: passed, 66/66 (new create-without-calendarId test).
- `dotnet test tests/Shiny.Geofencing.Regions.Tests`: passed, 54/54 (new AK/HI simple-ring and containment tests).
- Builds succeeded with no errors and no IL2xxx/IL3xxx warnings. The only warnings were CA1416/CA1422/nullable warnings on code I didn't change:
  - `Shiny.Gps`: net11.0-android, -ios, -maccatalyst, -macos, plus net11.0 via tests;
  - `Shiny.Geofencing`: net11.0-android, -ios, -maccatalyst;
  - `Shiny.Locations.Push`: net11.0, -android, -ios;
  - `Shiny.Mobile.LiveActivities`: net11.0-android;
  - `Shiny.AppFunctions.Extensions.AI`: net11.0;
  - `Shiny.Calendar.Extensions.AI`, `Shiny.Locations.Extensions.AI`, `Shiny.Geofencing.Regions.DocumentDb`: net11.0 via tests.
- Not run: anything on a device. The Android permission flow, Exported=false delivery, LiveActivities persistence/RecoverBuilder, the iOS protected-data retry and CLMonitor removal are verified by compilation and review only.
