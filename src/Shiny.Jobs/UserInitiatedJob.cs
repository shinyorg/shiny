using System;
using System.Threading;
using System.Threading.Tasks;

namespace Shiny.Jobs;


/// <summary>
/// Describes a job the user explicitly started (an export, a render, a large sync) that should keep running
/// after the app is backgrounded, with progress shown by the operating system.
/// </summary>
/// <param name="Identifier">
/// Unique identifier for this run - letters, digits, '.', '-' and '_' only. Only one run per identifier may be
/// active at a time. On iOS the task is submitted as <c>&lt;bundle id&gt;.userjob.&lt;Identifier&gt;</c>, which is
/// covered by the <c>&lt;bundle id&gt;.userjob.*</c> entry in <c>BGTaskSchedulerPermittedIdentifiers</c>.
/// </param>
/// <param name="Title">The headline the system progress UI shows (iOS Live Activity style banner, Android notification title).</param>
/// <param name="Subtitle">Optional supporting text under the title.</param>
/// <param name="RequiresNetwork">
/// The job needs a network connection. Android schedules the user-initiated job with a network constraint; when the
/// network is lost the run is not cancelled - it keeps going in process (wait out the outage) and Android restarts the
/// job once the network is back. iOS has no network constraint for this kind of task, so it is informational there.
/// </param>
/// <param name="Strategy">
/// What iOS does when it cannot start the task right away. Android starts user-initiated jobs immediately
/// and ignores it.
/// </param>
public record UserInitiatedJobRequest(
    string Identifier,
    string Title,
    string? Subtitle = null,
    bool RequiresNetwork = false,
    UserInitiatedSubmitStrategy Strategy = UserInitiatedSubmitStrategy.Fail
);


/// <summary>
/// What the OS does with a user-initiated job it cannot start right away (iOS <c>BGContinuedProcessingTaskRequest.SubmissionStrategy</c>).
/// </summary>
public enum UserInitiatedSubmitStrategy
{
    /// <summary>Refuse the submission - <c>RunUserInitiated</c> throws, and nothing runs.</summary>
    Fail,

    /// <summary>Queue the job and start it once the system has room. The system UI shows it as queued meanwhile.</summary>
    Queue
}


/// <summary>
/// A unit of work the user started explicitly - run with <see cref="IJobManager.RunUserInitiated{TJob}"/>.
/// </summary>
/// <remarks>
/// The job is created for each run (constructor injection from the container), so it may hold state for the
/// duration of a run. It is disposed afterwards when it implements <see cref="IDisposable"/> or
/// <see cref="IAsyncDisposable"/>.
/// </remarks>
public interface IUserInitiatedJob
{
    /// <summary>
    /// Does the work. Report progress through <paramref name="context"/> regularly - iOS expires a continued
    /// processing task that stops reporting progress.
    /// </summary>
    /// <param name="context">Reports progress and updates the text of the system progress UI.</param>
    /// <param name="cancelToken">
    /// Cancelled when the caller cancels, when the user stops the job from the system UI, or when the OS
    /// takes its time back (iOS expiration, Android stopping the job - except a lost network for a job with
    /// <see cref="UserInitiatedJobRequest.RequiresNetwork"/>, which Android restarts instead).
    /// </param>
    Task Run(IUserInitiatedJobContext context, CancellationToken cancelToken);
}


/// <summary>
/// Feeds a running user-initiated job's progress and text to the system progress UI.
/// </summary>
public interface IUserInitiatedJobContext
{
    /// <summary>The request this run was started with.</summary>
    UserInitiatedJobRequest Request { get; }

    /// <summary>
    /// Reports progress. iOS sets the task's <c>NSProgress</c>; Android redraws the job's notification
    /// (rate limited, so call it as often as you like).
    /// </summary>
    /// <param name="completed">Units done so far - clamped to <c>0..total</c>.</param>
    /// <param name="total">Total units of work. Zero shows indeterminate progress.</param>
    void ReportProgress(long completed, long total);

    /// <summary>
    /// Replaces the title and subtitle shown by the system progress UI (iOS <c>updateTitle(_:subtitle:)</c>,
    /// Android notification text).
    /// </summary>
    /// <param name="title">The new headline. Must not be empty.</param>
    /// <param name="subtitle">The new supporting text, or null for none.</param>
    void UpdateText(string title, string? subtitle = null);

    /// <summary>
    /// True once the user stopped the job from the system UI - check it when the run's cancellation token fires, to
    /// tell a user's "stop" (abandon the work) from the OS taking its time back (keep the work for later).
    /// Android 14+: JobScheduler stopped the job with stop reason <c>USER</c> (Task Manager). iOS 26+: iOS doesn't say
    /// whether the user or the system ended a <c>BGContinuedProcessingTask</c>, and it also expires a task whose
    /// progress stops moving - so an expiry counts as the user's only when <see cref="ReportProgress"/> moved
    /// <c>completed</c> forward within the last 10 seconds. A job that reports nothing, reports indeterminate
    /// progress, or is stalled (paused, waiting for a network) is treated as stopped by the system: when unsure the
    /// work is kept, not abandoned. Always false for a job run in process (no system UI to stop it from) and when
    /// the caller's token cancelled it.
    /// </summary>
    bool IsStoppedByUser => false;

    /// <summary>
    /// True when the OS itself runs this job with its own progress UI and keeps it going after the app is backgrounded:
    /// a <c>BGContinuedProcessingTask</c> on iOS 26+, a user-initiated JobScheduler job on Android 14+. False when it
    /// runs in process - iOS inside <c>BeginBackgroundTask</c> (older iOS, Mac Catalyst, tvOS, a missing
    /// <c>&lt;bundle id&gt;.userjob.*</c> Info.plist entry, or iOS reporting continued processing unavailable, as on the
    /// simulator or with Background App Refresh off), Android 13 and lower under a foreground service, and every other
    /// platform. <see cref="IJobManager.IsUserInitiatedSupported"/> says what the platform can do; this says what this
    /// run actually got - check it to change the UX (e.g. warn that the work stops shortly after backgrounding).
    /// </summary>
    bool IsSystemSupervised => false;
}
