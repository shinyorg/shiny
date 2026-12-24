# Data Sync bug-fix notes

## Items

| Scan item | Status | Files | What changed |
|---|---|---|---|
| Tier 1 #5 - Apple: no per-entity ordering | fixed | `src/Shiny.Data.Sync/Infrastructure/EntityOperationOrder.cs` (new, internal), `src/Shiny.Data.Sync/Platforms/Apple/DataSyncManager.cs`, `tests/Shiny.Data.Sync.Tests/EntityOperationOrderTests.cs` | Only the oldest queued op of an entity (same endpoint + entity id; CreatedAt, identifier tie-break) gets a native upload task. `Queue` and launch-time `Start` re-sends go through `TrySendHead`, which also claims the op (`startedThisProcess.TryAdd`) so Queue and the previous op leaving the outbox can't both send it. When an op leaves the outbox (sent, permanent failure, cancel, AcceptRemote) the repository Remove event sends the next op of that entity (skipped if a native task for it already exists from an older version). A head waiting out a retry keeps holding later ops back, so a retried stale op can't overwrite a newer one. Same semantics as the shared `HttpClientDataSyncProcess` loop (Android/Windows/Linux/Blazor). `CancelAll` / `CancelAll<T>` now remove waiting ops before canceling running tasks and mark them as canceling, so a canceled head can't hand its entity to an op that is being canceled too. Different entities still upload in parallel. |
| Tier 1 #10 - Android `DataSyncService`: no `OnTimeout`, loop not cancelled | fixed | `src/Shiny.Data.Sync/Platforms/Android/DataSyncService.cs`, `src/Shiny.Data.Sync/Infrastructure/HttpClientDataSyncProcess.cs`, `tests/Shiny.Data.Sync.Tests/HttpClientDataSyncProcessTests.cs` | Added `OnTimeout(int)` / `OnTimeout(int, ForegroundService)` overrides that log and `Stop()` (mirrors `HttpTransferService`). The service owns a `CancellationTokenSource` cancelled in `OnStop`; `HttpClientDataSyncProcess` gains an additive `Run(Action, CancellationToken)` overload (old `Run(Action)` forwards with `None`) whose loop links the token. A cancelled loop's completion callback returns without restarting/stopping, so a restart can't end up with two loops. An op whose send is cancelled mid-flight stays queued (InProgress, no retry marker) and the next loop resends it. |
| Tier 3 - Apple background-session completion handler off main thread (`DataSyncManager.cs:449-454`) | fixed | `src/Shiny.Data.Sync/Platforms/Apple/DataSyncManager.cs` | `TryCompleteSession` invokes the handler directly when on the main thread, otherwise `BeginInvokeOnMainThread`. Did not touch Shiny.Net.Http. |

## Release notes

#### Data Sync
- type=fix platform=iOS: Operations for the same record could upload out of order (each got its own background upload at once), so a Create and an Update could reach the server reversed and a retried older Update could overwrite a newer one; operations for one record now upload one at a time in the order they were queued (different records still upload in parallel), on iOS, tvOS and Mac Catalyst as on every other platform.
- type=fix platform=Android: The Data Sync foreground service didn't handle Android 15's `dataSync` time limit (`onTimeout`), so the app crashed when the limit was hit; the service now stops cleanly and queued operations resume on the next queue or app start.
- type=fix platform=Android: Stopping the Data Sync foreground service left its outbox loop running, so a restart could run two loops that sent the same pending operation twice; the loop is now cancelled with the service.
- type=fix platform=iOS: The background-session completion handler was invoked off the main thread after a background relaunch; it is now invoked on the main thread as iOS requires.

## Docs changes needed

- `src/content/docs/client/datasync/` (the page covering retry/ordering - wherever "Ordering is per entity" / retry policy is described): say ordering is per entity on **every** platform, including iOS/tvOS/Mac Catalyst - only the oldest queued op of a record has a background upload task; the next starts when it is sent, fails permanently, is canceled or is conflict-resolved. Different records upload in parallel.
- Same module, Android platform notes: the `dataSync` foreground service stops cleanly on the OS time limit (Android 15's 6-hour daily budget delivers `onTimeout`); queued ops stay in the outbox and the service is re-armed on the next `Queue` or app start.
- Skill updated (`skills/shiny-data-sync/SKILL.md`, Platform Behavior + Retry policy sections). Readme needed no change.

## Build / test results

- `dotnet test tests/Shiny.Data.Sync.Tests` - Passed 114/114 (10 new `EntityOperationOrderTests`, 1 new `CanceledLoop_StopsWithoutSending_AndLeavesOpsQueued`).
- `dotnet build src/Shiny.Data.Sync/Shiny.Data.Sync.csproj -f <tfm>` for `net11.0`, `net11.0-android`, `net11.0-ios`, `net11.0-maccatalyst`, `net11.0-tvos` - all succeeded, no warnings from Shiny.Data.Sync (existing warnings are in Shiny.Core / Shiny.Jobs). Windows TFM not built (no code under it changed beyond the shared Infrastructure files, which net11.0 covers).
- Apple ordering and Android timeout behaviour not verified on device (no device tests run, per brief).
