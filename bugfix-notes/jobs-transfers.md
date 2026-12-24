# Bug-fix round: jobs-transfers

Area: `src/Shiny.Jobs`, `src/Shiny.Net.Http`, `tests/Shiny.Jobs.Tests`, `tests/Shiny.Net.Http.Tests`.

## 1. Items

| Item | Status | Files | What changed / why |
|---|---|---|---|
| T1 #8 RunSingle tight retry loop (NEW) | fixed. Unreleased, no note (but see the pre-existing missing-file note below) | `Infrastructure/HttpClientHttpTransferProcess.cs` | A failed attempt (still queued, not user-paused) now waits `GetRetryDelay`: the poll interval, doubled per failure, capped at 2 min. Waits are cut short on resume, removal, CancelAll and connectivity changes. `FileNotFoundException` / `DirectoryNotFoundException` / `UnauthorizedAccessException` now **fail** the transfer (removed, `OnError(…, 0, ex)`, Error result). Before, they were `IOException`s and went to the "Network Disconnected" retry. This applies to the regular loop too. |
| T1 #9 iOS expiry treated as user stop (NEW) | fixed. Unreleased, no note | `Shiny.Jobs/Infrastructure/UserInitiatedJobContext.cs`, `Platforms/Apple/AppleUserInitiatedJobs.cs`, `UserInitiatedJob.cs` | Heuristic: an expiry counts as a user stop only when `ReportProgress` moved `completed` forward (with total > 0) within the last 10 s (`UserStopProgressWindow`). A paused transfer, an indeterminate transfer (no Content-Length, so no progress reported), a stall, or a job with no reports gives `IsStoppedByUser == false`: the transfer is handed back to the background session and not cancelled. Documented in code, readme and both skills. |
| T2 #20 RunSingle ignores Clear (NEW) | fixed. Unreleased, no note | `HttpClientHttpTransferProcess.cs` | On `RepositoryAction.Clear`, RunSingle cancels the active request and wakes any wait. The transfer is then gone, so RunSingle returns `Canceled` (no `OnCompleted`). |
| T2 #21 OnStopJob false on lost connectivity (NEW) | fixed. Unreleased, no note | `Platforms/Android/ShinyUserInitiatedJobService.cs`, `AndroidUserInitiatedJobs.cs` | For a `RequiresNetwork` job stopped with `STOP_REASON_CONSTRAINT_CONNECTIVITY` (API 31+), the run is marked suspended and **not** cancelled, and `OnStopJob` returns true so JobScheduler reschedules. The restarted `OnStartJob` re-attaches the notification and job parameters to the run that is still going. If the run finishes while suspended, `JobFinished` is skipped and the pending reschedule is cancelled. Every other stop reason behaves as before. |
| T2 #22 Apple callerRegistration leak (NEW) | fixed. Unreleased, no note | `Platforms/Apple/AppleUserInitiatedJobs.cs` | `RunContinued`'s `finally` disposes the registration (`ReleaseCaller`). The callback also withdraws only while this entry is still the `pending` one for the identifier. |
| T2 #23 Untrack/StopService not atomic (NEW) | fixed. Unreleased, no note | `Platforms/Android/ShinyUserInitiatedJobForegroundService.cs`, `AndroidUserInitiatedJobs.cs` | `TrackAndStart` / `UntrackAndStop` send the start/stop intent under the same lock as the run list, so a stop can't land after another run's start. |
| T2 #24 linked CTS leak + misleading "refused" (NEW) | fixed. Unreleased, no note | `AndroidUserInitiatedJobs.cs` | `UserInitiatedRun.ReleaseIfNotStarted()` disposes the linked CTS when the run never started (refused, withdrawn, failed FGS start) and blocks a late start. The `Java.Lang.Exception` → "Android refused…" wrap now covers only `BuildJobInfo`/`Schedule`, not the job's own run. |
| T3 Apple completion handler off main thread | fixed (HttpTransferManager half only; DataSync belongs to another agent) | `Platforms/Apple/HttpTransferManager.cs` | `TryCompleteSession` now invokes the handler inline on the main thread, or dispatches it to `DispatchQueue.MainQueue` otherwise. |
| T3 Apple temp file collision | fixed | `Platforms/Apple/PlatformExtensions.cs` | The temp file is now `<Cache>/shiny-transfers/<SHA256(identifier)>.upload.tmp`: one per transfer, deterministic so it can still be deleted, and in a writable folder. Old code: `Path.Combine(cache, absolutePath + ".tmp")` returned the absolute path, so the file landed next to the source. Upgrade caveat: an upload in flight across the upgrade leaves its old `.tmp` beside the source file, because cleanup now looks in the new location. |
| T3 late progress tick overwrites a pause | fixed | `HttpClientHttpTransferProcess.cs` | The progress read-modify-write now runs under `progressGate`. The pause handler (`PauseActive`, used by both Run and RunSingle) cancels the request, then under the same gate puts a transfer found `InProgress` back to `Paused` and raises a Paused update. Only progress ticks write `InProgress`, so a resume (`Pending`) is never clobbered. Real repo events fire outside the repository lock, so the gate can't deadlock. |
| T3 singleton job concurrent run | fixed | `Shiny.Jobs/AbstractJobManager.cs` | `RunJob(type, reg, token)` (used by the foreground timer, WorkManager, BGTask, Windows, `RunJob`, `RunAll`) keeps the in-flight run per job type. A second start joins it (awaits the same result, or gets a cancelled result if its own token fires) and never runs the singleton concurrently. |
| T4 Windows background task not `partial` | fixed (latent, no note) | `Platforms/Windows/ShinyJobsBackgroundTask.cs`, `Shiny.Jobs.csproj` | Made the class `partial` and the `LibraryImport`s `private static partial`. Made `IClassFactory` `internal` (SYSLIB1090) and added `AllowUnsafeBlocks` for the `-windows` TFM. The target is still disabled in the csproj. A forced Windows build still has two unrelated errors (not mine): an ambiguous `BackgroundTaskBuilder` in `Platforms/Windows/JobManager.cs:58`, and `MarshalInterface` unresolved at `ShinyJobsBackgroundTask.cs:147`. |

## 2. Release notes

#### HTTP Transfers
- type=fix platform=Android: A transfer whose upload file was deleted, or whose file couldn't be read or written, was retried forever as a network error. It now fails with `IHttpTransferDelegate.OnError`.
- type=fix platform=Android: Pausing a transfer during a progress update could be overwritten back to in-progress, so the transfer restarted on the next pass. The pause now holds.
- type=fix platform=iOS: The background session's completion handler is now called on the main thread, as UIKit requires.
- type=fix platform=iOS: Multipart and tus uploads wrote their temporary body next to the source file. Two uploads of the same file collided, and a read-only folder made the upload fail. The temporary file is now unique per transfer and lives in the app's cache folder.

(The managed-loop fixes also apply to Windows, Linux, macOS and .NET base. Use a broader `platform` if the docs component allows one.)

#### Jobs
- type=fix: A job could run twice at once, on the foreground timer and in WorkManager/BGTaskScheduler (or through `RunJob`). A second start now waits for the run in progress instead of running the job concurrently.

## 3. Docs changes

- `client/jobs/` (user-initiated jobs page):
  - `IsStoppedByUser` on iOS: an expiry counts as the user's only when `ReportProgress` moved `completed` forward within the last 10 s. Otherwise it's treated as the system's. Advise reporting real, advancing progress.
  - Android: a `RequiresNetwork` job that loses its network isn't cancelled. The run continues and Android restarts the job when the network returns.
  - Jobs: a second start of a running job joins the run in progress.
- `client/httptransfers/` (user-initiated transfers section):
  - On iOS, stopping a transfer from the system UI cancels it only when its progress was advancing. A paused or indeterminate transfer that iOS expires is handed back, not cancelled.
  - On Android, a lost network doesn't end the job.
  - Failed connections are retried with backoff (doubling, capped at 2 min).
  - A missing or unreadable upload file fails the transfer with `OnError`.
  - `CancelAll` stops user-initiated transfers.
- No page moves or redirects.

## 4. Build / test results

- `dotnet build src/Shiny.Jobs/Shiny.Jobs.csproj --no-incremental` (net11.0, -android, -ios, -maccatalyst, -tvos): 0 errors, 0 IL2xxx/IL3xxx warnings. The only warnings in touched files predate this change (CA1422 `BGTaskScheduler.Submit` in Apple JobManager, nullability in ShinyJobWorker). The CA1416 `StopReason.User` warning that was there before is now gone (guarded with `IsAndroidVersionAtLeast(31)`).
- `dotnet build src/Shiny.Net.Http/Shiny.Net.Http.csproj --no-incremental` (net11.0, -android, -ios, -maccatalyst, -tvos): 0 errors, 0 IL warnings. All remaining warnings predate this change. Windows isn't built on this host by default.
- Forced Windows build of Shiny.Jobs (`-p:TargetFrameworks=net11.0-windows10.0.19041.0 -p:EnableWindowsTargeting=true`): fails on the two errors described in the T4 row. The target is disabled in the csproj.
- `dotnet test tests/Shiny.Jobs.Tests`: 63 passed. New: `SingletonJobRunTests` (3) and `Context_HasProgressedWithin_OnlyAfterCompletedMovesForward`.
- `dotnet test tests/Shiny.Net.Http.Tests`: 166 passed. New: `RunSingleRetryTests` (backoff delays, no spinning on connection failure, missing raw/tus upload file fails, CancelAll returns Canceled, resume wakes a wait). The retry/pause/user-initiated subset was re-run 3× and passed each time.
- Not verified on a device: the iOS expiry heuristic, the Android connectivity reschedule (OnStopJob true → OnStartJob re-attach), the main-thread dispatch and the FGS start/stop ordering. All are platform-only code.
