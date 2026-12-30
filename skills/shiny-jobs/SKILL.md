---
name: shiny-jobs
description: Background job scheduling and execution for .NET MAUI (iOS/Android native OS schedulers) and in-process jobs for plain .NET, Linux, macOS, and Blazor WASM using Shiny.Jobs
auto_invoke: true
triggers:
  - background job
  - job manager
  - scheduled job
  - periodic job
  - background task
  - job registration
  - IJobManager
  - IJob
  - JobRegistration
  - Shiny.Jobs
  - foreground job
  - job constraints
  - job scheduling
  - user-initiated job
  - user initiated job
  - RunUserInitiated
  - IUserInitiatedJob
  - IUserInitiatedJobContext
  - UserInitiatedJobRequest
  - UserInitiatedSubmitStrategy
  - AddUserInitiatedJobs
  - IsUserInitiatedSupported
  - IsStoppedByUser
  - IsSystemSupervised
  - BGContinuedProcessingTask
  - BGContinuedProcessingTaskRequest
  - continued processing task
  - user-initiated data transfer
  - UIDT
  - setUserInitiated
  - RUN_USER_INITIATED_JOBS
  - long running export
  - keep running in background with progress
---

# Shiny Jobs

Shiny.Jobs provides cross-platform background job scheduling and execution. On iOS and Android it uses the native OS schedulers (`BGTaskScheduler` / AndroidX `WorkManager`); on Windows it uses COM-activated background tasks. On plain .NET targets (Linux, macOS server, Blazor WASM, console, etc.) it runs an in-process managed `JobManager` driven by a recurring timer — jobs run only while the host process is alive; there is no OS-level scheduler on those targets. All platforms support the same constraints (network availability, charging, battery).

> **Blazor WASM caveat**: background jobs only run while the tab is open and foregrounded. Service Worker / Periodic Background Sync cannot invoke C# because the SW has no access to the Blazor WASM runtime. For true background HTTP work on Blazor, use `Shiny.Net.Http` (`AddBlazorHttpTransfers`).

## When to Use This Skill

- The user wants to schedule background work that runs periodically
- The user needs to run tasks when the app is not in the foreground
- The user asks about job constraints (network, charging, battery)
- The user wants to register or manage background jobs
- The user needs foreground job execution on a timer
- The user asks about `IJobManager`, `IJob`, `JobRegistration`, or related types
- The user starts long work from a button (export, render, upload, big sync) that must keep running when the app is backgrounded, with system progress UI - **user-initiated jobs** (iOS 26 `BGContinuedProcessingTask`, Android 14 user-initiated jobs / UIDT)

## Library Overview

| Item       | Value                                                                                  |
|------------|----------------------------------------------------------------------------------------|
| NuGet      | `Shiny.Jobs`                                                                           |
| Namespace  | `Shiny.Jobs` (types); `Shiny` (registration extensions)                                |
| Platforms  | iOS, tvOS, Android, Windows (native OS); Linux, macOS, Blazor WASM, .NET base (in-process) |

### tvOS

tvOS carries the same `BGTaskScheduler` iOS does, so jobs schedule and run identically — same `BGTaskSchedulerPermittedIdentifiers` and `processing` background mode in Info.plist, same "the OS decides when" semantics. As on iOS, jobs do not run on the simulator. There is no MAUI on tvOS, so register through `Shiny.Hosting.Native`, not `UseShiny()`.

## Setup

Register jobs during service configuration. Each job is registered by its CLR type using `AddJob<TJob>` with optional fluent configuration. The job's `Type` is its unique identity — there is no separate string identifier.

```csharp
using Shiny;
using Shiny.Jobs;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();

        builder.Services.AddJob<MySyncJob>(r => r
            .WithForeground()
            .WithInternet(InternetAccess.Any)
            .WithBatteryNotLow()
        );

        return builder.Build();
    }
}
```

`AddJob<TJob>` registers the infrastructure on first call (job manager + lifecycle task + battery/connectivity dependencies), then adds your job. Subsequent calls only add jobs.

### iOS Setup

Add the following background task identifiers to your `Info.plist` under `BGTaskSchedulerPermittedIdentifiers`:

- `com.shiny.job`
- `com.shiny.jobpower`
- `com.shiny.jobnet`
- `com.shiny.jobpowernet`

Also enable the `processing` background mode.

### Android Setup

No additional manifest setup is required. Shiny.Jobs uses AndroidX `WorkManager` under the hood (minimum periodic interval: 15 minutes).

### Windows Setup

Windows uses COM-activated in-process background tasks. Call `ShinyJobsBackgroundTask.RegisterComServer()` once in your `App` constructor before any trigger registration, and declare a matching `windows.comServer` extension in your appx manifest. Note: no background-mode triggering exists today on Windows — tasks fire while the process is running.

### Plain .NET Setup (Linux, macOS, Blazor WASM, Console)

On the base .NET TFM there is no native OS scheduler — Shiny runs an in-process managed `JobManager` on a recurring timer (default 30s; configurable via the static `JobManager.Interval` property, minimum 15s, maximum 5 minutes). Jobs only execute while the host process is alive.

There is **no separate `Shiny.Jobs.Blazor` package** — reference `Shiny.Jobs` directly on all plain .NET targets (Blazor WASM included). `AddJob` registers `IConnectivity` and `IBattery` for you on every target - `Shiny.Core` picks the Linux or browser implementation at runtime. Plain .NET on **Windows or macOS** (a console, service or Avalonia desktop head, not MAUI) has no battery API, so no `IBattery` is registered there; the `JobManager` then treats the machine as mains powered (`WithCharging()` / `WithBatteryNotLow()` always pass). Register your own `IBattery` if you need real readings. To replace the defaults with your own implementation on any target, register yours **before** `AddJob` — the auto-registration never replaces an existing one.

```csharp
using Shiny;
using Shiny.Jobs;

// Linux / Blazor WASM - battery + connectivity are registered by AddJob
// Windows / macOS console - no IBattery needed (treated as mains powered); register one to get real readings
services.AddJob<MySyncJob>(r => r
    .WithForeground()
    .WithInternet(InternetAccess.Any)
);
```

The in-process `JobManager` is an `IShinyStartupTask`, so the Shiny host must run: `UseShiny()` in a MAUI app (including Linux GTK and macOS), `await host.Services.UseShiny()` after `Build()` on Blazor WASM, or `host.Run()` from `HostBuilder` in a console/service app.

**Blazor WASM caveat**: the in-process `JobManager` only runs while the tab is open. Background tabs are throttled (~1 min timer floor on Chromium), may be frozen after ~5 minutes, and iOS Safari kills background WASM aggressively. There is no way to run C# jobs via Service Worker Background Sync because the SW has no access to the WASM runtime. For background HTTP work specifically, use `Shiny.Net.Http` (`AddBlazorHttpTransfers`).

## User-Initiated Jobs

Work the **user explicitly started** and is waiting on - an export, a render, a large sync - that keeps running after the app is backgrounded, with progress UI owned by the OS. It is not scheduled: you start it, from the foreground, and await it.

```csharp
using Shiny.Jobs;

public class ExportVideoJob(IVideoExporter exporter) : IUserInitiatedJob
{
    public async Task Run(IUserInitiatedJobContext context, CancellationToken cancelToken)
    {
        var frames = exporter.FrameCount;
        for (var i = 0; i < frames; i++)
        {
            cancelToken.ThrowIfCancellationRequested();     // user stopped it from the system UI, or the OS expired it
            await exporter.RenderFrame(i, cancelToken);
            context.ReportProgress(i + 1, frames);          // iOS NSProgress / Android notification - rate limited for you
        }
        context.UpdateText("Export complete", exporter.OutputName);
    }
}

// from a button handler - the app MUST be in the foreground
var result = await jobManager.RunUserInitiated<ExportVideoJob>(
    new UserInitiatedJobRequest("export-video", "Exporting video", "Preparing…")
);
if (!result.Success)
    logger.LogWarning(result.Exception, "Export failed or was stopped");
```

| Platform | What runs it | `IsUserInitiatedSupported` |
|---|---|---|
| iOS 26+ | `BGContinuedProcessingTaskRequest` submitted as `<bundle id>.userjob.<Identifier>` (launch handler registered for that concrete identifier on first use); system progress UI; expiration (user stop / resource pressure) cancels the token; `SetTaskCompleted` from the outcome. On the simulator / with Background App Refresh off iOS answers `Unavailable` and the job runs in process | `true` once `<bundle id>.userjob.*` is in Info.plist |
| iOS < 26, Mac Catalyst, tvOS | In process inside `UIApplication.BeginBackgroundTask` (about 30 s after backgrounding) | `false` |
| Android 14+ (API 34) | `JobInfo.Builder.SetUserInitiated(true)` in JobScheduler namespace `shiny.userjobs`, run by `ShinyUserInitiatedJobService`, which posts a progress notification at once (`JobService.SetNotification`) | `true` |
| Android 8-13 | In process while `ShinyUserInitiatedJobForegroundService` (no foreground-service type) keeps the app foreground | `false` |
| net11.0 / Linux / macOS / Windows / Blazor | In process, no system UI | `false` |

Rules when generating code:

1. **Implement `IUserInitiatedJob`**, not `IJob`. It is **created per run** with constructor injection (`ActivatorUtilities`) - **no registration needed**, and it may keep per-run state. It is disposed afterwards if it implements `IDisposable`/`IAsyncDisposable`.
2. **Register the manager**: `services.AddUserInitiatedJobs()` (or any `AddJob<T>()`, which does the same). `AddHttpTransfers` also registers it on iOS/Android.
3. **Start from the foreground only.** iOS and Android refuse the request otherwise and `RunUserInitiated` **throws `InvalidOperationException`** (also for an identifier already running, or `UserInitiatedSubmitStrategy.Fail` when iOS has no room). Failures *inside* the job - including cancellation - come back as `JobRunResult` (`Success`, `Exception`), they are not thrown.
4. **`Identifier`**: letters, digits, `.`, `-`, `_` only (max 200) - validated, `ArgumentException` otherwise. One active run per identifier. `Title` must be non-empty.
5. **Report progress regularly** - iOS expires a continued processing task that stops reporting. `ReportProgress(completed, total)` clamps `completed` to `0..total`; `total == 0` is indeterminate. `UpdateText(title, subtitle)` changes the system UI text.
6. **Honor the token** - it fires when the caller cancels, when the user stops the job (iOS system UI, Android Task Manager) or when the OS takes its time back. On Android a job with `RequiresNetwork: true` that loses its network is **not** cancelled: Shiny returns `true` from `onStopJob`, the run keeps going in process (wait out the outage yourself), and JobScheduler restarts the job - and its notification - once the network is back; every other Android stop cancels and is never rescheduled. When the token fires, `context.IsStoppedByUser` says whether the user stopped it (abandon the work) or the OS did (keep it for later): Android 14+ stop reason `USER`; on iOS 26+ an expiry isn't attributed and iOS also expires a task whose progress stops moving, so it counts as the user's only when `ReportProgress` moved `completed` forward within the last 10 seconds - report real, advancing progress; a job reporting nothing, indeterminate progress or a stall (paused, waiting for a network) is treated as the system stopping it. Always `false` in process and for a caller cancel.
7. **`RequiresNetwork: true`** for network work - Android sets a network constraint (Android 14 requires one on every user-initiated job, so Shiny adds it anyway if the OS rejects the job without it). iOS ignores it.
8. **`Strategy: UserInitiatedSubmitStrategy.Queue`** lets iOS queue the request (the system UI shows it as queued) instead of failing; Android ignores it.
9. Check `jobManager.IsUserInitiatedSupported` when the UX differs (e.g. warn that the export stops shortly after backgrounding when it is `false`). It says what the platform can do; **`context.IsSystemSupervised`** says what this run actually got - `true` only for an iOS 26+ `BGContinuedProcessingTask` or an Android 14+ JobScheduler user-initiated job, `false` for every in-process run (including iOS 26 on the simulator or with Background App Refresh off, where `IsUserInitiatedSupported` is `true` but iOS reports continued processing unavailable). Check it inside `Run` when the job's behavior should differ.

### iOS setup (user-initiated)

Add **`<bundle id>.userjob.*`** - the app's own bundle ID, e.g. `com.mycompany.myapp.userjob.*` - to `BGTaskSchedulerPermittedIdentifiers` (alongside the four `com.shiny.job*` entries if you also schedule jobs). iOS refuses continued processing identifiers that don't start with the bundle ID. **Never generate `com.shiny.userjob.*`** - that 7.4.0 entry never worked; when a user-initiated job runs in process because of the Info.plist, Shiny logs a warning naming the entry to add. Apps that don't use user-initiated jobs or transfers need no Info.plist entry and no change. Without the entry, iOS 26 runs user-initiated jobs in process inside `BeginBackgroundTask` and `IsUserInitiatedSupported` is `false`.

```xml
<key>BGTaskSchedulerPermittedIdentifiers</key>
<array>
    <string>com.mycompany.myapp.userjob.*</string>
</array>
```
 No background mode is needed for continued processing. One launch handler serves every user-initiated job, Shiny.Net.Http's user-initiated transfers included.

### Android setup (user-initiated)

Nothing - the package adds `RUN_USER_INITIATED_JOBS` and `FOREGROUND_SERVICE` to the merged manifest and declares `ShinyUserInitiatedJobService` (`BIND_JOB_SERVICE`) and `ShinyUserInitiatedJobForegroundService` (no `foregroundServiceType`, so no Play Console foreground-service declaration). On Android 13+ request `POST_NOTIFICATIONS` if you want the progress notification visible. The notification uses `ShinyAndroidForegroundService.NotificationChannelId` and the app's notification icon.

## Code Generation Instructions

When generating job-related code, follow these conventions:

1. **Implement `IJob` directly** for simple jobs, or **inherit from the `Job` abstract base class** for jobs that need a minimum interval between runs (`MinimumTime`).
2. **The job's CLR type is its identity** — do not invent a separate string identifier. Pass `typeof(TJob)` to `RunJob(...)`; iterate `GetJobs()` for the registered set.
3. **Use constructor injection** — job classes are resolved through DI. Inject dependencies through the constructor.
4. **`IJob.Run` takes only `CancellationToken`** — there is no `JobInfo` argument. If a job needs configuration, inject it through the constructor or read from a settings store.
5. **Honor the `CancellationToken`** — the platform may cancel a run on time-budget expiry; check `cancelToken.ThrowIfCancellationRequested()` between work units.
6. **Use `WithForeground()`** when the job should also execute periodically while the app is in the foreground (driven by `JobLifecycleTask` — platform builds only). The timer stops when the app is backgrounded and a batch never overlaps another. On a normal launch the foreground jobs run straight away; when the OS launches the process in the background (iOS `BGTask` / silent push / location, Android WorkManager or a service - `UIApplication.ApplicationState == Background`, or process importance below visible) they do **not** run at start, so a background launch never runs them twice. They run, and the timer starts, on the first foreground.
7. **Use `WithInternet(InternetAccess.Any | Unmetered)`** to require connectivity before the job runs. `Unmetered` maps to WorkManager's `NetworkType.Unmetered` on Android; for foreground runs it means internet that is neither constrained (roaming / Low Data Mode) nor cellular. iOS `BGProcessingTaskRequest` has no unmetered constraint, so there `Unmetered` background jobs only require connectivity.
8. **Use `WithCharging()` / `WithBatteryNotLow()`** for power-sensitive jobs — be aware these may delay a job indefinitely under hostile conditions.
9. **Call `RequestAccess()`** (on the concrete `JobManager` via `AbstractJobManager`) before relying on background execution, so you can guide the user if a platform configuration is missing.
10. **Register jobs at host build time** via `services.AddJob<TJob>(...)`. There is no public runtime-register API on `IJobManager`.

### Conventions

- Job class names should end with `Job` (e.g., `DataSyncJob`, `CleanupJob`).
- Place job classes in a `Jobs/` folder or namespace within the project.
- Always handle exceptions inside `Run` gracefully; unhandled exceptions are caught by the manager, logged, and surfaced via the returned `JobRunResult`.
- Job instances are resolved per run from the DI container — keep them scoped-safe (no long-lived per-job state outside DI).

## Best Practices

- **Check `RequestAccess()` on startup** and guide the user if background jobs are not available (`AccessState.NotSetup`, `AccessState.Restricted`, `AccessState.Denied`, etc.).
- **Keep jobs short-lived** — background execution time is limited by the OS, especially on iOS where `BGProcessingTask` budgets are short.
- **Use constraints wisely** — `DeviceCharging = true` or `BatteryNotLow = true` means the job may not run for extended periods under hostile conditions.
- **Prefer `InternetAccess.Any` over `Unmetered`** unless the job transfers large amounts of data.
- **Use the `Job` base class with `MinimumTime`** when the OS may invoke your job more often than necessary and you want a simple in-memory throttle.
- **Use `RunJob(typeof(TJob))`** for event-driven on-demand runs of a registered job. The job runs normally (inline); there is no extended-execution / background-task wrapping. A start while the same job is already running joins that run rather than running it twice. A job must not start itself from its own `Run` (`RunJob` of its own type, or `RunAll()`): that nested start returns a failed `JobRunResult` (`InvalidOperationException`) at once instead of waiting for itself.

## Reference Files

- [API Reference](reference/api-reference.md)
