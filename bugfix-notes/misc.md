# Bug-fix round: misc area

All items below were checked against the code before fixing. None of them were introduced in this round (all
modules shipped before 7.4.0), so every user-visible fix gets a release note.

## 1. Items

| Scan item | Status | Files | What changed |
|---|---|---|---|
| T1 #18 Linux gamepad: motion node never found | fixed | `Shiny.Gamepad/Platforms/Net/Linux/LinuxGamepadManager.cs` | `ResolveHidParent` now uses a managed `realpath(3)` (`RealPath`) that resolves every symlink along the sysfs path. `GetFullPath` only normalised the text, so the gamepad and its sibling motion node never compared equal |
| T1 #19 Android screen recorder: video/audio drift after pause | fixed | `ScreenRecorder/Infrastructure/PauseClock.cs` (new), `Platforms/Android/{AndroidScreenRecording,VideoSurfaceEncoder,AudioTrackEncoder}.cs` | One shared `PauseClock` records pauses as spans of CLOCK_MONOTONIC (taken at Pause/Resume) and maps both tracks by the sample's own timestamp. Both tracks now remove exactly the paused time. Audio stamps count paused frames so they stay on the video clock. The video encoder also sets `KEY_REPEAT_PREVIOUS_FRAME_AFTER` (100 ms), so a static screen keeps producing frames and a video-only file runs to Stop and matches `Elapsed`. `PauseTimeline` (Apple/Windows) is unchanged |
| T3 Android `MediaMuxerSink.cs:91`: first IDR dropped | fixed | `Platforms/Android/MediaMuxerSink.cs` | Samples written before the last track registers are copied and held (capped at 16 MB), then flushed in order right after `MediaMuxer.Start()`. Before, they were dropped |
| T3 `LinuxScreenRecorder` invented 1920x1080 | fixed | `ScreenRecorder.Linux/{LinuxScreenRecorder,LinuxScreenRecording}.cs`, `Encoders/EncoderCommandBuilder.cs`, `Encoders/Mp4VideoSize.cs` (new) | With no portal size, the GStreamer caps leave width/height to PipeWire. ffmpeg scales from the grabbed size (`scale=w='trunc(min(iw,MAX)/2)*2':h=-2`), keeping the aspect ratio. When the size wasn't known up front, the result's Width/Height are read back from the MP4's `tkhd` |
| T3 `AppleScreenRecording` pause before first frame lost | fixed | `Platforms/Apple/AppleScreenRecording.cs` | A pause/resume before the sink exists is remembered (`pausedBeforeSink`) and applied when the sink is created |
| T3 Apple/macOS cancelled or failed start leaves capture running | fixed | `Platforms/Apple/AppleScreenRecording.cs`, `Platforms/MacOS/MacOSScreenRecording.cs` | Start waits on a completion that cancellation doesn't touch (`WaitAsync(ct)`). On cancel or failure the session is marked abandoned (samples and delegate callbacks ignored). Once ReplayKit/ScreenCaptureKit answers, capture is stopped and the sink, stream and output file are released |
| T3 AppFunctions `Analyzer.cs:321-343` BCL structs as property bags | fixed | `AppFunctions.SourceGenerators/Analyzer.cs` | Result object types in `System.*` / `Microsoft.*` are rejected with SHAF003, so a build that used to succeed now fails (see Risks) |
| T3 AppFunctions `Analyzer.cs:464-466` inherited properties ignored | fixed | same | `PublicProperties` walks the base-type chain (base first; the most-derived declaration wins). This applies to results, requests and entities |
| T3 `GameKitProvider.cs:342-349` Present throws on the main thread | fixed | `GameCenter/Platforms/Apple/GameKitProvider.cs` | `PresentSignIn` catches the failure on the main thread, fails the pending sign-in with it (no crash, no hang), and holds the sheet so a later interactive sign-in can show it. macOS with no `ContentViewController` now throws `NoUserInterface` instead of silently doing nothing |
| T3 `CalendarStoreImpl.Apple.cs:250-312` series update / null CalendarId | fixed | `Calendar/Platforms/Shared/CalendarStoreImpl.Apple.cs` | Updating with a plain series id saves with `EKSpan.FutureEvents` from the first occurrence (the whole series, matching Android). Occurrence ids still use `ThisEvent`. A null `CalendarId` on update keeps the current calendar; only create falls back to the default |
| T3 `AppFunctionDispatcher.cs:84-96` entity ids probed before the gate | fixed | `AppFunctions/AppFunctionDispatcher.cs` | If binding fails (unknown entity id, bad argument), the delegate gate (and the OpensApp gate) runs first with `Request == null`, and a refusal is returned instead of the binding error. A successful bind runs the gate exactly as before |
| T4 Type 4 NFC oversized write wipes the tag | fixed | `Nfc/Infrastructure/Tags/Type4TagProtocol.cs` | `MaxSize` is capped at what short APDUs can address (32 KB minus the length field), so a message past it throws `NdefMessageTooLargeException` before the length is zeroed. Before, it was zeroed, then the write failed at offset 0x8000 |
| T4 Screen Recorder failed Stop looks like a cancel and keeps the file | fixed | `ScreenRecorder/AbstractScreenRecording.cs` | A failed `OnStop` records the failure and deletes the partial output. Later `Stop` calls throw "failed to stop" with the original as `InnerException` |
| T4 Blazor `DotNetObjectReference` leak per recording | fixed | `ScreenRecorder/Platforms/Net/Browser/BlazorScreenRecording.cs` | The reference is disposed after Stop (the JS module already drops its copy) and when Start fails. It was only disposed on Cancel |
| T4 Linux portal cancelled request leaks its waiter | fixed | `ScreenRecorder.Linux/Portal/PortalRequestWatcher.cs` | A cancelled `Wait` removes its own waiter. Unclaimed early responses are also bounded at 32, because the match rule sees other clients' Request.Response signals too |
| T4 IAP webhook de-dup not atomic in one process | fixed | `InAppPurchases.Server/Infrastructure/NotificationDispatchGate.cs` (new), `InAppPurchaseWebhookProcessor.cs`, `InAppPurchaseServerExtensions.cs` | A singleton keyed async lock holds `{platform}:{notificationId}` around check, handlers and mark, so a concurrent redelivery waits and then sees the mark. A failed first attempt still lets the retry run |
| T4 Skia renderer leading feeds dropped, typefaces leak | fixed | `Printing.Rendering/SkiaPrintDocumentRenderer.cs` | Space requested while no page is open (leading feeds, feeds after a cut) is kept and applied when the next page begins; a trailing feed still never adds a blank page. Typefaces are cached per (family, bold) for the process. They are not disposed because SkiaSharp hands the same managed wrapper to every caller matching a native typeface |
| Extra (coordinator) `ScreenCastPortal.cs` `MessageWriter` passed by value | fixed | `ScreenRecorder.Linux/Portal/ScreenCastPortal.cs` | `WriteHeader` / `WriteStringOption` now take `ref MessageWriter` (CLAUDE.md D-Bus rule 1); all 7 call sites pass `ref writer`. The Linux build succeeds. Not exercised on a real bus |

## 2. Release notes

#### Gamepads
- type=fix platform=Linux: Motion sensors on Linux controllers (DualSense, DualShock 4, Switch Pro) are found again. Sibling evdev nodes are now matched by resolving their sysfs symlinks, so `SetMotionEnabled` no longer throws on every controller.

#### Screen Recording
- type=fix platform=Android: Video and audio stay in sync after pause and resume. Both tracks now remove exactly the paused time; before, video could run seconds ahead of audio after a pause on a static screen, getting worse with every pause.
- type=fix platform=Android: A static screen no longer ends the recording early. The encoder repeats the last frame, so a video-only file runs until `Stop` and its duration matches `Elapsed`.
- type=fix platform=Android: Recordings no longer start with undecodable frames. Samples that arrive before the muxer starts, including the first keyframe, are held and written instead of dropped.
- type=fix platform=Linux: Recordings keep the screen's aspect ratio when the portal gives no size and on the FFmpeg (x11grab) path. Before, they were stretched to an assumed 1920x1080. The result's `Width` and `Height` are now the real ones, read back from the file.
- type=fix platform=Linux: The ScreenCast portal messages are now written correctly. The D-Bus header and option helpers wrote to a copy of the message writer, which could corrupt the `CreateSession`, `SelectSources` and `Start` calls.
- type=fix platform=Linux: Cancelling `Start` while the portal picker is open no longer leaves a stale request registered for the life of the connection.
- type=fix platform=iOS: A pause before ReplayKit delivered its first frame is no longer lost.
- type=fix platform=iOS,macOS: A cancelled or failed `Start` no longer leaves ReplayKit or ScreenCaptureKit capturing in the background. Capture is stopped and its partial file removed once the system answers the start.
- type=fix: A failed `Stop` no longer looks like a cancel. The partial, unplayable file is deleted, and later `Stop` calls throw with the original failure as `InnerException` instead of "the recording was cancelled".
- type=fix platform=Blazor: Each recording no longer leaks a `DotNetObjectReference` (and the session behind it). It is now released after `Stop` and when `Start` fails.

#### NFC
- type=fix platform=Windows,macOS,Linux: Writing an NDEF message too large for a Type 4 tag no longer wipes the tag. Short APDUs can't address more than 32 KB, so `MaxSize` now reports that limit and an oversized message throws `NdefMessageTooLargeException` before anything is written. Before, the tag was emptied and the write failed part-way.

#### App Functions
- type=fix: The delegate gate now runs before argument errors are reported. A caller your delegates would refuse gets `Denied` instead of `NotFound`, so it can no longer probe which entity ids exist. When binding fails, `OnInvoking` sees `context.Request == null`.
- type=fix: Inherited public properties of result, request and entity records are now included. Before, a base record's properties were silently missing.
- type=fix breaking: Framework types such as `Guid` and `TimeSpan` used in a result are now rejected with SHAF003. They used to be serialized as a meaningless bag of their properties (`Ticks`, `Days`, ...). Expose them as `string` instead.

#### Game Center
- type=fix platform=iOS,macOS: Signing in while no window is available (still launching, or in the background) no longer crashes the app or leaves `SignInAsync` waiting forever. The sign-in fails with `NoUserInterface`, and the next interactive sign-in shows the sheet.

#### Calendar Store
- type=fix platform=iOS,macOS: `UpdateEvent` with a series id now updates the whole recurring series, as on Android, instead of detaching and editing only the first occurrence. An update with no `CalendarId` keeps the event in its calendar instead of moving it to the default calendar.

#### In-App Purchases
- type=fix: A store redelivery that arrives while the first delivery is still running its handlers is no longer dispatched twice on the same server. Dispatches of the same notification id are serialised within the process; across instances, use a shared `IPurchaseEventDeduplicator` as before.

#### Printing
- type=fix: The PDF renderer no longer drops feeds at the start of a document or right after a cut. It also stops creating a new typeface for every text run; one per font family and weight is now reused.

## 3. Docs changes needed (docs repo)

- `client/screenrecorder/*`: on Linux, without a portal size and on the FFmpeg path, the recording keeps the source size and aspect ratio (`MaxWidth` caps the width on FFmpeg; without a portal size GStreamer doesn't scale). Result `Width`/`Height` are read from the file. In the lifecycle section: a failed `Stop` deletes the partial file, and later `Stop` calls rethrow it wrapped (not "cancelled").
- `client/calendarstore/*`: `UpdateEvent` with a plain series id updates the whole series on Apple and Android, and a null `CalendarId` on update keeps the current calendar.
- `client/appfunctions/*`: in the result types table, framework types (`Guid`, `TimeSpan`, ...) are rejected (SHAF003) and inherited properties are included. In the delegates section, when binding fails the delegates still run first with `Request == null`.
- `client/nfc/*` (PC/SC section): Type 4 `MaxSize` is capped at about 32 KB (short APDUs).
- `client/inapppurchases/server*`: de-dup is atomic within one process (a concurrent redelivery waits for the first); multi-instance still needs a shared deduplicator.

## 4. Build / test results

- `dotnet test tests/Shiny.Gamepad.Tests` - 56 passed (3 new `RealPathTests`)
- `dotnet test tests/Shiny.ScreenRecorder.Tests` - 94 passed (new: `PauseClockTests`, `PortalRequestWatcherTests`, FFmpeg/GStreamer size and MP4 `tkhd` tests, failed-Stop state test)
- `dotnet test tests/Shiny.Nfc.Tests` - 105 passed (new: oversized Type 4 write leaves the tag intact)
- `dotnet test tests/Shiny.Mobile.InAppPurchases.Server.Tests` - 122 passed. The new concurrent-redelivery test fails with the gate disabled (2 dispatches) and passes with it
- `dotnet test tests/Shiny.AppFunctions.SourceGenerators.Tests` - 49 passed; `tests/Shiny.AppFunctions.Tests` - 50 passed
- `dotnet test tests/Shiny.Printers.Tests --filter PrintDocumentRendering` - 9 passed (3 new feed tests)
- `dotnet test tests/Shiny.Calendar.Tests` - 65 passed; `tests/Shiny.GameCenter.Tests` - 37 passed
- Builds, 0 errors and no IL2xxx/IL3xxx: `Shiny.ScreenRecorder` -f net11.0 / -android / -ios / -maccatalyst / -macos / -tvos (`--no-incremental`; only the pre-existing CA1422 ReplayKit-obsolete warnings remain); `Shiny.ScreenRecorder.Linux`; `Shiny.GameCenter` -ios / -maccatalyst / -macos; `Shiny.Calendar` -ios / -maccatalyst / -macos; `Shiny.Gamepad` net11.0
- `tests/Shiny.TrimTests/run.sh` - 15/15 passed (trimmed), including ScreenRecorder start/stop
- Not verified on hardware: the Linux gamepad realpath (unit-tested against a symlinked miniature sysfs), the Android A/V sync and muxer hold, the Apple/macOS abandoned-start cleanup, the Linux portal changes (no bus available here), and GameKit presentation
