# Bug-fix round 2 - misc area (+ browser rows from hosting-build-browser)

Base `c79a626a`. Last release tag `v7.3.2`.

## 1. Items

### misc.md

| item | status | files | what changed / why |
|---|---|---|---|
| high - IAP Android `OnPurchasesUpdated` never completes the in-flight purchase on OK + empty / old-product list (Deferred) | fixed | `src/Shiny.Mobile.InAppPurchases/Platforms/Android/InAppPurchaseManager.cs` | An OK update with no purchases, or one holding the replaced (old) product, now completes the flow. A subscription change that returns no purchase for the new product resolves as `Pending` (with the old subscription when Play returns it) instead of hanging `PurchaseAsync` and holding the purchase lock. |
| high - Blazor `printPdf` data: URL cross-origin, `printUrl` cross-origin, C# reports Submitted | fixed | `src/Shiny.Printing/wwwroot/shiny-printing.js` | PDF loads from a same-origin `blob:` URL (revoked afterwards); `print()` failures reject the promise, so `BlazorPrintService` returns `Failed` with the error; a cross-origin `printUrl` rejects up front with a clear message. C# unchanged (it already maps a `JSException` to `Failed`). |
| high - Contacts Android `Update` drops unmodelled columns (phonetic, PO box, IS_PRIMARY, website TYPE...) | fixed | `src/Shiny.Contacts/Platforms/Android/ContactStoreImpl.cs`, new `src/Shiny.Contacts/Internals/RowReconciler.cs` | `Update` no longer deletes and re-inserts. It reads the existing rows and reconciles: unchanged values (matched by value) are untouched, edited values update their own row in place writing only the model's columns, new values insert, removed values delete by row id. |
| medium - Android types outside the enums collapse and are written back collapsed | fixed (round-trip) | same | TYPE/LABEL are written only when the row does not already read as the model's type+label, so WORK_MOBILE / DOMESTIC_PARTNER etc. survive an unrelated update. Reading still maps them to `Other` (adding enum members would be a public API change - not done). |
| medium - Android aggregate: deletes across every raw contact, everything written to `rawContactIds[0]` | fixed | same | Values stay in the raw contact they came from (updates by row id); new values go to a local / Google raw contact (ranked by `ACCOUNT_TYPE`) rather than the lowest id. |
| medium - Contacts Apple `Update` rebuilds addresses from 5 fields; Main->Work, iPhone->Mobile | fixed | `src/Shiny.Contacts/Platforms/Shared/ContactStoreImpl.Apple.cs` | Phones, emails, addresses, dates, relations and URLs are merged into the stored labeled values (same `RowReconciler`): an unchanged value keeps its labeled value (label and identifier), an edited address is a mutable copy of the stored one (sub-locality, sub-admin area, ISO country code kept), a label is only replaced when the stored one does not read as the model's type. |
| medium - Apple print `Present` / `PrintToPrinter` false -> task never completes | fixed | `src/Shiny.Printing/Platforms/Apple/ApplePrintService.cs` | A `false` return completes with `PrintResult.Failed(...)`. |
| medium - Blazor HTML/image print: onload before append, blank dialog then double print | fixed | `src/Shiny.Printing/wwwroot/shiny-printing.js` | The iframe is inserted before `onload` is attached, and HTML / image content loads through `srcdoc` (same origin, `load` waits for images) instead of `document.write`. |
| medium - Gamepad Linux gyro 57.3x too large (deg/s resolution) | fixed - unreleased, no note | `src/Shiny.Gamepad/Platforms/Net/Linux/LinuxGamepad.cs` | Gyro axes x pi/180. The motion node was only reachable after the unreleased RealPath fix, so no shipped build reported motion. |
| medium - Calendar Android: deleting a modified occurrence (exception row) deletes it outright | fixed | `src/Shiny.Calendar/Platforms/Android/CalendarStoreImpl.cs` | `EventRow` reads `ORIGINAL_ID` / `ORIGINAL_INSTANCE_TIME`. Deleting an exception row sets its status to cancelled; with `deleteSeries` it cuts the master series at the exception's original start (falls back to cancelling when the master is gone). |
| medium - Calendar Windows: update of an expanded instance moves the whole series | fixed | `src/Shiny.Calendar/Platforms/Windows/CalendarStoreImpl.cs` | Instances now carry an occurrence id (`EventOccurrenceId`, from `OriginalStartTime`, now fetched); `GetEvent` / `UpdateEvent` use `GetAppointmentInstanceAsync`, `DeleteEvent` uses `DeleteAppointmentInstanceAsync` unless `deleteSeries`. Behaviour change: Windows event ids for recurring instances now have the `{id}|{ms}` form, as on Android/Apple. |
| medium - Calendar Apple: write-only app can never upgrade to full access | fixed | `src/Shiny.Calendar/Platforms/Shared/CalendarStoreImpl.Apple.cs` | `RequestAccess(ReadWrite)` while `WriteOnly` on iOS 17+/macOS 14+ runs `RequestFullAccessToEvents` (the upgrade prompt). |
| low - IAP server `MarkProcessedAsync` with `RequestAborted` | fixed | `src/Shiny.Mobile.InAppPurchases.Server/Infrastructure/InAppPurchaseWebhookProcessor.cs` | `CancellationToken.None` once handlers have committed. |
| low - ScreenRecorder failed-Stop deletes output on caller's own token cancel (regression) | fixed - unreleased, no note | `src/Shiny.ScreenRecorder/AbstractScreenRecording.cs` | The stop runs as one task with `CancellationToken.None`; the caller's token only bounds its wait. A later `Stop` awaits the same task and gets the result; `Cancel` waits for a pending stop before deleting. The output is only deleted when the stop itself fails. Test added. |
| low - ScreenRecorder Linux: no portal size -> odd sizes reach x264enc, MaxWidth ignored (regression) | fixed - unreleased, no note | `src/Shiny.ScreenRecorder.Linux/Encoders/EncoderCommandBuilder.cs`, `LinuxScreenRecorder.cs` | Unknown-size caps are stepped even ranges `width=(int)[2,<MaxWidth or 16384>,2],height=(int)[2,16384,2],pixel-aspect-ratio=1/1`, so videoscale rounds to even and scales down to MaxWidth keeping the aspect ratio. Tests updated/added. Not run against a real GStreamer (relies on stepped int-range caps, GStreamer >= 1.0). |
| low - ScreenRecorder Windows: static screen ends at last change | fixed | `src/Shiny.ScreenRecorder/Platforms/Windows/WindowsScreenRecording.cs` | The newest captured frame is held (pool raised to 3 buffers) and written once more stamped at the stop time before end-of-stream. Built only; not run on Windows. |
| low - Calendar Apple: absolute-date alarms read as 0 and rebuilt as relative | fixed | `CalendarStoreImpl.Apple.cs` | Absolute alarms read as their distance before the start; on update an alarm whose offset still matches a requested reminder is kept as-is, others removed, new offsets added relative. |
| low - Calendar Apple: predicate truncates ranges over 4 years | fixed | `CalendarStoreImpl.Apple.cs`, `src/Shiny.Calendar/Internals/CalendarHelpers.cs` (`DateWindows`) | Ranges are queried in <= 4-year windows and de-duplicated by event id + occurrence date. Tests added. |
| low - Printing Apple `HtmlWebView` registration never disposed | fixed | `src/Shiny.Printing/Platforms/Apple/HtmlWebView.cs` | Registration stored and unregistered on completion. |
| low - Printing Android WebViews never destroyed; `Print` ignores its token | fixed | `src/Shiny.Printing/Platforms/Android/AndroidPrintService.cs` | `HtmlToPdf` destroys its WebView once the PDF is written. `Print` checks the token before starting and, for HTML, cancels (StopLoading + Destroy + `Cancelled`) while the page is still loading; once handed to the print dialog the adapter owns the view (not destroyed). |
| low - Printers browser: `describe` failure leaves device open | fixed | `src/Shiny.Printers/Browser/BrowserPrinterConnection.cs` | `disconnect` + dispose the opened handle when `describe` throws or is cancelled. |
| low - Contacts Apple `RequestAccess` maps limited to Available | fixed | `ContactStoreImpl.Apple.cs` | Granted returns `GetCurrentAccess()` (Restricted for iOS 18 limited). |
| low - AppFunctions Android cancelled `WaitForDispatcher` reported as AppUnknownError | fixed | `src/Shiny.AppFunctions/Platforms/Android/ShinyAppFunctionService.cs` | An `OperationCanceledException` after the system's cancel is reported as `Cancelled`. |

### hosting-build-browser.md (rows assigned to this area)

| item | status | files | what changed |
|---|---|---|---|
| high - printing data: URL / printUrl cross-origin | fixed | see above | (same row as misc high) |
| medium - printing iframe load-before-write | fixed | see above | (same row as misc medium) |
| medium - ScreenRecorder Start cancelled while picker open leaves JS capturing | fixed | `src/Shiny.ScreenRecorder/wwwroot/screen-recorder.js`, `Platforms/Net/Browser/BlazorScreenRecording.cs` | JS tracks the start in flight (also refuses a second start while one is pending); .NET calls a new `abortStart` on cancellation - a pending start stops the stream the user picks and throws, a finished one is cancelled. Trim scenario added. |
| low - Gamepad `DotNetObjectReference` leak on failed/cancelled/repeated start | fixed | `src/Shiny.Gamepad/Platforms/Net/Browser/BlazorGamepadManager.cs` | Reference reused (`??=`); a failed start calls JS `stop` and disposes it. Trim scenario added. |
| low - NFC cancelled scan leaks session reference while JS scans | fixed | `src/Shiny.Nfc/Platforms/Net/Browser/WebNfcManager.cs` | Any non-JS failure (cancellation) calls JS `stop` and disposes the reference. |

### Extras

None.

## 2. Release notes

#### In-App Purchases
- type=fix platform=Android: A subscription change with `SubscriptionReplacementMode.Deferred` (or any purchase flow Google Play answered with no purchase) no longer leaves `PurchaseAsync` waiting forever and blocking every later purchase; a deferred change now returns `Pending`.
- type=fix: The server webhook records a notification as processed even if the store drops the connection after the handlers succeeded, so a retry no longer runs the handlers again.

#### Printing
- type=fix platform=Blazor: `PrintJob.Pdf` now opens the browser's print dialog (the PDF was loaded from a cross-origin `data:` URL, so nothing printed), and a print the browser blocks - including `PrintJob.HtmlUrl` for a page on another origin - returns `Failed` instead of `Submitted`.
- type=fix platform=Blazor: `PrintJob.Html` and `PrintJob.Image` no longer show a blank print dialog before (or instead of) the content.
- type=fix platform=iOS: `Print` no longer hangs when the print sheet cannot be shown (another print already showing, unprintable content); it returns `Failed`.
- type=fix platform=iOS: HTML printing and `HtmlToPdf` with a long-lived cancellation token no longer keep every off-screen web view alive.
- type=fix platform=Android: `HtmlToPdf` releases its off-screen WebView as soon as the PDF is written, and cancelling `Print` while an HTML page is still loading now cancels it.
- type=fix platform=Blazor: A browser printer whose connection failed after the device was opened (Web Bluetooth / WebUSB / Web Serial) is now disconnected, so the next request no longer fails with "device busy".

#### Contacts
- type=fix platform=Android: `Update` no longer loses data the model does not hold - phonetic names, PO box and neighbourhood, organization office and job description, the default phone number / email, and phone, email and relation types outside the enums (e.g. work mobile, relative) are kept.
- type=fix platform=Android: `Update` on a contact linked across accounts (e.g. Google + WhatsApp) keeps each value in the account it came from and adds new values to the local or Google one, instead of moving everything into whichever raw contact had the lowest id.
- type=fix platform=iOS: `Update` keeps an address's sub-locality, sub-administrative area and ISO country code, and no longer turns a "main" number into "work" or an "iPhone" number into "mobile".
- type=fix platform=iOS: `RequestAccess` returns `Restricted` for iOS 18 limited access, matching `GetCurrentAccess()`.

#### Calendar
- type=fix platform=Android: Deleting a moved or edited occurrence of a recurring event now cancels it instead of bringing the original occurrence back at its old time.
- type=fix platform=Windows: Updating one occurrence of a recurring appointment now changes only that occurrence instead of moving the whole series to its date, and deleting an occurrence removes just that occurrence unless `deleteSeries` is set (recurring instances now carry occurrence ids).
- type=fix platform=iOS: An app with write-only calendar access can now request full access and get the iOS 17+ upgrade prompt.
- type=fix platform=iOS: Updating an event keeps its absolute-date alarms instead of turning them into alarms at the event start.
- type=fix platform=iOS: `GetEvents` / `Query` over a range longer than four years return every event instead of silently stopping after the fourth year.

#### Screen Recorder
- type=fix platform=Windows: A video-only recording of a screen that stops changing now runs to the time `Stop` was called instead of ending at the last change.
- type=fix platform=Blazor: Cancelling `Start` while the browser's screen picker is open no longer leaves the browser capturing with every later `Start` failing as "already in progress".

#### Gamepad
- type=fix platform=Blazor: A failed or cancelled start no longer leaks a JS interop reference and leaves the page's polling loop running.

#### NFC
- type=fix platform=Blazor: A cancelled `Scan` start now stops Web NFC scanning and releases its session.

#### App Functions
- type=fix platform=Android: A call the system cancels while the app is still starting is reported as cancelled instead of an unknown app error.

(Unreleased, no note: ScreenRecorder cancelled-Stop deleting the output, ScreenRecorder Linux unknown-size caps, Gamepad Linux gyro units.)

## 3. Docs changes

- `client/printing/` (Shiny.Printing / browser page): Blazor can only print same-origin content - `PrintJob.HtmlUrl` to another origin returns `Failed`; fetch it and print as HTML/PDF. iOS: a second `Print` while a sheet is showing returns `Failed`.
- `client/contactstore/` (Update section): replace "written to its first raw contact, and the covered fields of the others are removed" with: each value is written back to the entry it came from, changing only modelled columns; unmodelled data (phonetic names, PO box, primary flags, exact labels, Apple address extras) survives; new values go to a local/Google raw contact.
- `client/calendarstore/`: delete-series table, Windows row -> "Deletes that instance (`DeleteAppointmentInstanceAsync`); a series id deletes the appointment" / "Deletes the appointment and its recurrence"; occurrence ids now apply on Windows too; deleting a modified occurrence cancels it; write-only apps can request `ReadWrite` later for the upgrade prompt.
- `client/inapppurchases/` (subscriptions / replacement): Deferred replacement returns `Pending`; the new subscription arrives through `PurchaseUpdated` at renewal.
- `client/screenrecorder/`: `Stop(ct)` token only bounds the wait - the stop finishes and a later `Stop()` returns the recording.
- `client/gamepad/` (motion): angular velocity is rad/s on every platform including Linux.

## 4. Build / test results

- `dotnet test tests/Shiny.ScreenRecorder.Tests` - 96/96 passed (new: cancelled Stop wait, unknown-size caps with MaxWidth).
- `dotnet test tests/Shiny.Calendar.Tests` - 68/68 passed (new: `DateWindows`).
- `dotnet test tests/Shiny.Contacts.Tests` - 5/5 passed (new project, added to `Shiny.slnx`; `InternalsVisibleTo` in `Shiny.Contacts.csproj`).
- `tests/Shiny.TrimTests/run.sh` - 22/22 passed (trimmed), including the two new scenarios (Gamepad failed start, ScreenRecorder cancelled start).
- Builds, all succeeded with no IL2xxx/IL3xxx warnings: Shiny.Contacts (net11.0, -android, -ios, -maccatalyst, -macos); Shiny.Calendar (net11.0-android, -ios, -maccatalyst, -macos, -windows10.0.19041.0 with `EnableWindowsTargeting=true`); Shiny.ScreenRecorder (net11.0, -android, -ios, -macos, -windows10.0.19041.0 with `EnableWindowsTargeting=true`); Shiny.ScreenRecorder.Linux; Shiny.Printing (net11.0, -android, -ios, -maccatalyst); Shiny.Printers; Shiny.Gamepad (net11.0); Shiny.Nfc (net11.0); Shiny.Mobile.InAppPurchases (net11.0-android); Shiny.Mobile.InAppPurchases.Server; Shiny.AppFunctions (net11.0-android).
- Not run on any device / browser / Windows / Linux machine: printing iframe behaviour, WGC frame repeat, GStreamer stepped caps, Android contact reconciliation, Windows appointment instances and the Play Billing deferred payload are judged from the platform docs.
