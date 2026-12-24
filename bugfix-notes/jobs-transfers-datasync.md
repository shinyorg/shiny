# Bug-fix round 2: jobs-transfers-datasync

Base: `c79a626a` (the worktree branch started at `ab3899f5` and was fast-forwarded to `c79a626a` first).

## Items

| # | scan item | status | files | what changed / why |
|---|---|---|---|---|
| 1 | Android user-initiated job FGS: stop intent `StopSelf()` kills a run started in between | fixed (unreleased, no note) | `src/Shiny.Jobs/Platforms/Android/ShinyUserInitiatedJobForegroundService.cs` | `OnStartCommand` override: a stop intent re-checks `runs` under `sync` and is ignored while a run is tracked; the lock is held through the stop, so a run tracked after the check sends its start once the service is down |
| 2 | Apple Data Sync: Cancel/CancelAll during interceptors is undone by `repository.Set` upsert, next op sent concurrently | fixed | `src/Shiny.Data.Sync/Platforms/Apple/DataSyncManager.cs` | `SendOperation` uses `repository.Update` after the hooks; if the op is gone it cancels the unstarted task, drops the claim and the temp file, and never resumes it |
| 3 | Data Sync: `HttpClient.Timeout` caught as "op removed" → re-sent forever, never reaches MaxAttempts | fixed | `src/Shiny.Data.Sync/Infrastructure/HttpClientDataSyncProcess.cs`, tests | `catch (OperationCanceledException) when (cancelSrc.IsCancellationRequested)`; any other cancellation goes through `HandleTransient` (backoff, then `OnError` after `MaxAttempts`) |
| 4 | HTTP transfers: connection reset mid-upload (`Unknown` + IOException) / `ResponseEnded` treated as permanent | fixed | `src/Shiny.Net.Http/Infrastructure/HttpClientHttpTransferProcess.cs`, tests | `IsConnectionFailure` also accepts `ResponseEnded`, and `Unknown` whose inner exception is `IOException` / `SocketException` (`Java.IO.IOException` on Android). Other no-status errors (TLS, invalid response, plain Unknown) still fail |
| 5 | Android `Queue` throws `ForegroundServiceStartNotAllowedException` from background after persisting; `Resume` starts the FGS for job-owned transfers | fixed (Resume part unreleased) | `src/Shiny.Data.Sync/Platforms/Android/DataSyncManager.cs`, `src/Shiny.Net.Http/Platforms/Android/HttpTransferManager.cs` | `TryStartService` catches and logs in both managers (the old `TryStartServiceAfterJob` folded into it); `Resume` skips the service for a transfer `UserInitiatedTransfers.IsClaimed` |
| 6 | `DataSyncService` / `HttpTransferService` exported with no permission | fixed | `src/Shiny.Data.Sync/Platforms/Android/DataSyncService.cs`, `src/Shiny.Net.Http/Platforms/Android/HttpTransferService.cs` | `Exported = false` (only the app's own explicit intents start them) |
| 7 | `RunOwned` never completes `owner` if overridden `LogJob` throws → joiners hang forever | fixed (unreleased, no note) | `src/Shiny.Jobs/AbstractJobManager.cs`, tests | `catch (ex) { owner.TrySetResult(new JobRunResult(reg, ex)); throw; }` - joiners get a failed result, the owner still rethrows as before |
| 8 | Re-entrancy: job calling `RunJob(itself)` / `RunAll()` from its `Run` joins itself → hangs | fixed (unreleased, no note) | `src/Shiny.Jobs/AbstractJobManager.cs`, tests | `AsyncLocal` frame chain set in `RunOwned`; `RunJob` for a type whose run is in progress on the current flow returns a failed `JobRunResult` (`InvalidOperationException`) at once and logs a warning. Also covers A→B→A cycles. The frame only counts while it is still the registered run, so work a job spawned that outlives it isn't blocked |
| 9 | HTTP transfers: progress tick `Set` resurrects a transfer `Cancel` removed | fixed | `src/Shiny.Net.Http/Infrastructure/HttpClientHttpTransferProcess.cs` | `PublishProgress` and `PauseActive`'s re-pause use `repository.Update`; a `RepositoryException` with the transfer gone is ignored. No unit test: needs an interleaving the in-memory fake can't force deterministically |
| 10 | `RunSingle` lost wake-up between an attempt and `Wait` | fixed (unreleased, no note) | `src/Shiny.Net.Http/Infrastructure/HttpClientHttpTransferProcess.cs`, tests | wake counter: each turn records it before reading the transfer; `Wait` returns at once if a wake landed since. Side effect: the first tus attempt's `Set(TusUploadUri)` on a still-`Pending` transfer counts as a wake, so if that attempt fails, one backoff is skipped (once per transfer) |

## Release notes

#### Data Sync
- type=fix platform=iOS: Canceling an operation (`Cancel` / `CancelAll`) while an interceptor or `OnBeforeSend` was still preparing its request no longer re-queues and uploads it anyway, and the entity's next operation no longer goes out alongside it.
- type=fix: An outbox request that timed out (`HttpClient.Timeout`) was re-sent on every pass forever, never reaching `MaxAttempts` and holding back the entity's later operations; it is now retried with backoff like any transient failure and fails through `OnError` once `MaxAttempts` is spent (Android, Windows, Linux, macOS, Blazor).
- type=fix platform=Android: `Queue` no longer throws when Android refuses to start the foreground service from the background (Android 12+, or Android 15 with the dataSync budget spent) - the operation was already saved, so a retrying caller queued a duplicate; it is now logged and the operation is sent on the next app start.
- type=fix platform=Android: The data sync foreground service is no longer exported, so other apps can't stop it.

#### HTTP Transfers
- type=fix: An upload whose connection dropped while the body was being sent (or whose server closed before answering) failed with `OnError` and was removed; it is now retried like other connection failures (Android, Windows, Linux, macOS, .NET).
- type=fix: A transfer cancelled while a progress update was being saved could reappear in the queue and start again from scratch; a cancelled transfer now stays cancelled.
- type=fix platform=Android: `Queue` and `Resume` no longer throw when Android refuses to start the foreground service from the background - the transfer stays queued and continues on the next app start.
- type=fix platform=Android: The HTTP transfer foreground service is no longer exported, so other apps can't stop it.

#### Jobs
- (none - items 1, 7 and 8 are in unreleased 7.4.0 code)

## Docs changes

- `src/content/docs/client/datasync/` (retry policy section, wherever transient failures are listed): add "a request timeout (`HttpClient.Timeout`)" to the transient list; on the Android platform notes, say `Queue` from the background never throws when the foreground service can't start - the op is sent on the next app start, don't re-queue.
- `src/content/docs/client/httptransfers/` (managed loop / retry text): a request that fails with no HTTP status because the connection did (refused, DNS, reset while sending the upload body, server closing before answering) is retried, not failed. Android: `Queue` / `Resume` from the background don't throw when the foreground service can't start.
- `src/content/docs/client/jobs/` (where `RunJob` / the singleton-join behaviour of 7.4.0 is described): a job that starts itself from its own `Run` (`RunJob` of its own type, or `RunAll()`) gets a failed `JobRunResult` (`InvalidOperationException`) back immediately instead of waiting for itself.

## Build / test results

- `dotnet build src/Shiny.Jobs/Shiny.Jobs.csproj` (net11.0, net11.0-android): succeeded, no warnings in touched files, no IL warnings.
- `dotnet build src/Shiny.Net.Http/Shiny.Net.Http.csproj` (net11.0, -android, -ios, -maccatalyst, -tvos, …): succeeded; plus `-f net11.0-windows10.0.19041.0 -p:EnableWindowsTargeting=true`: succeeded.
- `dotnet build src/Shiny.Data.Sync/Shiny.Data.Sync.csproj` (all Mac TFMs): succeeded; plus the Windows TFM with `EnableWindowsTargeting`: succeeded.
- Only warnings in touched files are pre-existing CA1416 (`ForegroundService.TypeDataSync` on API 26-28) in `DataSyncService.cs` / `HttpTransferService.cs`, on lines not changed.
- `tests/Shiny.Jobs.Tests`: 65/65 pass (2 new; both fail - time out - against the unfixed `AbstractJobManager`).
- `tests/Shiny.Net.Http.Tests`: 175/175 pass (9 new; the wake test and 3 classification cases fail against the unfixed process).
- `tests/Shiny.Data.Sync.Tests`: 116/116 pass (2 new).
- Not verified on a device: item 1 (AMS stopSelf ordering), item 2 (canceling a not-yet-resumed `NSURLSessionUploadTask` - its `DidCompleteWithError` finds no op and just cleans up), item 5 (Android FGS refusal), item 6.
