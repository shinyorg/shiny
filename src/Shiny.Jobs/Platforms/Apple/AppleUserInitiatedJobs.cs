using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BackgroundTasks;
using CoreFoundation;
using Foundation;
using Microsoft.Extensions.Logging;
using Shiny.Jobs.Infrastructure;
using UIKit;

namespace Shiny.Jobs;


/// <summary>
/// Runs user-initiated jobs on Apple platforms: iOS 26+ submits a <c>BGContinuedProcessingTask</c>, which the
/// system shows with its own progress UI and keeps running after the app is backgrounded. Everything older
/// (and Mac Catalyst / tvOS, which have no continued processing task) runs the job in process inside
/// <c>UIApplication.BeginBackgroundTask</c> - roughly 30 seconds once the app is backgrounded.
/// </summary>
static class AppleUserInitiatedJobs
{
    /// <summary>The prefix every submitted task identifier carries.</summary>
    internal const string IdentifierPrefix = "com.shiny.userjob.";

    /// <summary>The entry the app lists in <c>BGTaskSchedulerPermittedIdentifiers</c>.</summary>
    internal const string WildcardIdentifier = IdentifierPrefix + "*";

#if IOS
    static int registered;

    [System.Runtime.Versioning.SupportedOSPlatformGuard("ios26.0")]
    [System.Runtime.Versioning.UnsupportedOSPlatformGuard("maccatalyst")]
    static bool IsContinuedProcessingAvailable => OperatingSystem.IsIOSVersionAtLeast(26) && !OperatingSystem.IsMacCatalyst();

    /// <summary>True once the wildcard launch handler is registered (iOS 26+, permitted in Info.plist).</summary>
    internal static bool IsRegistered => Volatile.Read(ref registered) == 1;
#else
    /// <summary>Always false - only iOS has <c>BGContinuedProcessingTask</c>.</summary>
    internal static bool IsRegistered => false;
#endif


    internal static bool IsPermittedInInfoPlist(string identifier)
    {
        var permitted = NSBundle.MainBundle.ObjectForInfoDictionary("BGTaskSchedulerPermittedIdentifiers") as NSArray;
        if (permitted == null)
            return false;

        for (nuint i = 0; i < permitted.Count; i++)
        {
            var value = permitted.GetItem<NSString>(i)?.ToString();
            if (String.Equals(value, identifier, StringComparison.Ordinal))
                return true;
        }
        return false;
    }


#if IOS
    static readonly ConcurrentDictionary<string, PendingRun> pending = new(StringComparer.Ordinal);


    /// <summary>
    /// Registers the one launch handler every user-initiated task (Shiny.Jobs and Shiny.Net.Http) goes
    /// through. Safe to call more than once.
    /// </summary>
    internal static void TryRegister(ILogger logger)
    {
        if (!IsContinuedProcessingAvailable)
            return;

        if (!IsPermittedInInfoPlist(WildcardIdentifier))
        {
            logger.LogDebug("'{Identifier}' is not in BGTaskSchedulerPermittedIdentifiers - user-initiated jobs run in process", WildcardIdentifier);
            return;
        }

        if (Interlocked.Exchange(ref registered, 1) == 1)
            return;

        try
        {
            var result = BGTaskScheduler.Shared.Register(WildcardIdentifier, null, OnLaunch);
            if (!result)
            {
                Interlocked.Exchange(ref registered, 0);
                logger.LogWarning("iOS refused the user-initiated job launch handler for '{Identifier}' - user-initiated jobs run in process", WildcardIdentifier);
            }
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref registered, 0);
            logger.LogWarning(ex, "Could not register the user-initiated job launch handler for '{Identifier}'", WildcardIdentifier);
        }
    }


    static void OnLaunch(BGTask task)
    {
        if (pending.TryGetValue(task.Identifier, out var run) && task is BGContinuedProcessingTask continued && IsContinuedProcessingAvailable)
            run.Launch(continued);
        else
            task.SetTaskCompleted(false); // a request from a process that has since died - nothing is waiting for it
    }
#endif


    internal static async Task Run(
        UserInitiatedJobRequest request,
        Func<IUserInitiatedJobContext, CancellationToken, Task> run,
        ILogger logger,
        CancellationToken cancelToken
    )
    {
#if IOS
        if (IsRegistered && IsContinuedProcessingAvailable)
        {
            await RunContinued(request, run, logger, cancelToken).ConfigureAwait(false);
            return;
        }
#endif
        await RunInBackgroundTask(request, run, logger, cancelToken).ConfigureAwait(false);
    }


    static async Task RunInBackgroundTask(
        UserInitiatedJobRequest request,
        Func<IUserInitiatedJobContext, CancellationToken, Task> run,
        ILogger logger,
        CancellationToken cancelToken
    )
    {
        // see the CancellationTokenSource note in JobManager - the expiration handler may outlive the run
        var cancelSrc = CancellationTokenSource.CreateLinkedTokenSource(cancelToken);
        var taskId = UIApplication.BackgroundTaskInvalid;
        var ended = 0;

        void End()
        {
            if (Interlocked.Exchange(ref ended, 1) == 0 && taskId != UIApplication.BackgroundTaskInvalid)
                UIApplication.SharedApplication.EndBackgroundTask(taskId);
        }

        taskId = UIApplication.SharedApplication.BeginBackgroundTask(IdentifierPrefix + request.Identifier, () =>
        {
            logger.LogWarning("User-initiated job '{Identifier}' ran out of background time", request.Identifier);
            if (Volatile.Read(ref ended) == 0)
            {
                try
                {
                    cancelSrc.Cancel();
                }
                catch (ObjectDisposedException) { }
            }
            End();
        });

        try
        {
            await run(new InProcessUserInitiatedJobContext(request), cancelSrc.Token).ConfigureAwait(false);
        }
        finally
        {
            End();
            cancelSrc.Dispose();
        }
    }


#if IOS
    [System.Runtime.Versioning.SupportedOSPlatform("ios26.0")]
    [System.Runtime.Versioning.UnsupportedOSPlatform("maccatalyst")]
    static async Task RunContinued(
        UserInitiatedJobRequest request,
        Func<IUserInitiatedJobContext, CancellationToken, Task> run,
        ILogger logger,
        CancellationToken cancelToken
    )
    {
        // BGContinuedProcessingTaskRequest is only accepted from the foreground - say so instead of letting the
        // submission fail with an opaque BGTaskSchedulerErrorCode
        if (!IsAppActive())
            throw new InvalidOperationException($"User-initiated job '{request.Identifier}' must be started while the app is in the foreground - iOS only accepts BGContinuedProcessingTaskRequest from an active app");

        var identifier = IdentifierPrefix + request.Identifier;
        var entry = new PendingRun(request, run, logger, cancelToken);
        if (!pending.TryAdd(identifier, entry))
            throw new InvalidOperationException($"User-initiated job '{request.Identifier}' is already submitted");

        try
        {
            var native = new BGContinuedProcessingTaskRequest(identifier, request.Title, request.Subtitle ?? String.Empty)
            {
                Strategy = request.Strategy == UserInitiatedSubmitStrategy.Queue
                    ? BGContinuedProcessingTaskRequestSubmissionStrategy.Queue
                    : BGContinuedProcessingTaskRequestSubmissionStrategy.Fail
            };

            await Submit(native, request.Identifier).ConfigureAwait(false);

            logger.LogDebug("Submitted user-initiated job '{Identifier}'", identifier);
            await entry.Completion.ConfigureAwait(false);
        }
        finally
        {
            pending.TryRemove(new(identifier, entry));

            // a refused submission never launches, so Launch never disposes it - left registered, a later cancel of
            // the caller's token would withdraw a retry submitted under the same identifier
            entry.ReleaseCaller();
        }
    }


    [System.Runtime.Versioning.SupportedOSPlatform("ios26.0")]
    [System.Runtime.Versioning.UnsupportedOSPlatform("maccatalyst")]
    static async Task Submit(BGContinuedProcessingTaskRequest native, string identifier)
    {
        NSError? error = null;
        if (OperatingSystem.IsIOSVersionAtLeast(27))
        {
            // iOS 27 obsoletes the synchronous submit - the completion handler reports every error condition
            var tcs = new TaskCompletionSource<NSError?>(TaskCreationOptions.RunContinuationsAsynchronously);
            BGTaskScheduler.Shared.Submit(native, e => tcs.TrySetResult(e));
            error = await tcs.Task.ConfigureAwait(false);
        }
        else if (!BGTaskScheduler.Shared.Submit(native, out error))
        {
            error ??= new NSError(new NSString("BGTaskSchedulerErrorDomain"), 0);
        }

        if (error != null)
            throw new InvalidOperationException($"iOS refused user-initiated job '{identifier}': {error.LocalizedDescription}");
    }


    static bool IsAppActive()
    {
        if (NSThread.IsMain)
            return UIApplication.SharedApplication.ApplicationState == UIApplicationState.Active;

        var state = UIApplicationState.Background;
        DispatchQueue.MainQueue.DispatchSync(() => state = UIApplication.SharedApplication.ApplicationState);
        return state == UIApplicationState.Active;
    }


    sealed class PendingRun
    {
        readonly UserInitiatedJobRequest request;
        readonly Func<IUserInitiatedJobContext, CancellationToken, Task> run;
        readonly ILogger logger;
        readonly CancellationToken callerToken;
        readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly CancellationTokenRegistration callerRegistration;
        int launched;


        public PendingRun(
            UserInitiatedJobRequest request,
            Func<IUserInitiatedJobContext, CancellationToken, Task> run,
            ILogger logger,
            CancellationToken callerToken
        )
        {
            this.request = request;
            this.run = run;
            this.logger = logger;
            this.callerToken = callerToken;

            // cancelled before iOS launched it (a queued request) - withdraw it, but only while this run is still
            // the one submitted under the identifier
            this.callerRegistration = callerToken.Register(() =>
            {
                var identifier = IdentifierPrefix + request.Identifier;
                if (Volatile.Read(ref this.launched) == 0 &&
                    !this.completion.Task.IsCompleted &&
                    pending.TryGetValue(identifier, out var current) &&
                    ReferenceEquals(current, this))
                {
                    BGTaskScheduler.Shared.Cancel(identifier);
                    this.completion.TrySetCanceled(callerToken);
                }
            });
        }


        public Task Completion => this.completion.Task;


        /// <summary>Stops watching the caller's token - once the run is over or its submission was refused.</summary>
        public void ReleaseCaller() => this.callerRegistration.Dispose();


        [System.Runtime.Versioning.SupportedOSPlatform("ios26.0")]
    [System.Runtime.Versioning.UnsupportedOSPlatform("maccatalyst")]
        public void Launch(BGContinuedProcessingTask task)
        {
            if (Interlocked.Exchange(ref this.launched, 1) == 1 || this.completion.Task.IsCompleted)
            {
                task.SetTaskCompleted(false);
                return;
            }

            // NOT disposed with `using`: iOS holds the expiration handler for the task's lifetime
            var cancelSrc = CancellationTokenSource.CreateLinkedTokenSource(this.callerToken);
            var completed = 0;
            void Complete(bool success)
            {
                if (Interlocked.Exchange(ref completed, 1) == 0)
                    task.SetTaskCompleted(success);
            }

            var context = new ContinuedProcessingContext(this.request, task);
            task.ExpirationHandler = () =>
            {
                // The user stopped it from the system UI, or iOS took it back - iOS doesn't say which. iOS also
                // expires a task whose progress stops moving (a paused transfer, a download with no length), so
                // the stop counts as the user's only when progress advanced within UserStopProgressWindow: the
                // system doesn't end a task that is visibly progressing except under heavy resource pressure. When
                // unsure it is NOT a user stop, so the job keeps its work for later rather than abandoning it.
                var byUser = context.HasProgressedWithin(UserInitiatedJobContext.UserStopProgressWindow);
                this.logger.LogInformation(
                    "User-initiated job '{Identifier}' expired - {Reason}",
                    this.request.Identifier,
                    byUser ? "progress was advancing, treated as stopped by the user" : "no recent progress, treated as the system ending it"
                );
                if (Volatile.Read(ref completed) == 0)
                {
                    if (byUser)
                        context.MarkStoppedByUser();

                    try
                    {
                        cancelSrc.Cancel();
                    }
                    catch (ObjectDisposedException) { }
                }
                Complete(false);
            };

            _ = Task.Run(async () =>
            {
                try
                {
                    await this.run(context, cancelSrc.Token).ConfigureAwait(false);
                    Complete(true);
                    this.completion.TrySetResult();
                }
                catch (OperationCanceledException ex)
                {
                    Complete(false);
                    this.completion.TrySetCanceled(ex.CancellationToken);
                }
                catch (Exception ex)
                {
                    Complete(false);
                    this.completion.TrySetException(ex);
                }
                finally
                {
                    this.callerRegistration.Dispose();
                }
            });
        }
    }


    [System.Runtime.Versioning.SupportedOSPlatform("ios26.0")]
    [System.Runtime.Versioning.UnsupportedOSPlatform("maccatalyst")]
    sealed class ContinuedProcessingContext : UserInitiatedJobContext
    {
        readonly BGContinuedProcessingTask task;

        // NSProgress is cheap and thread safe, so every report goes straight through
        public ContinuedProcessingContext(UserInitiatedJobRequest request, BGContinuedProcessingTask task)
            : base(request, TimeSpan.Zero)
        {
            this.task = task;
        }


        string? renderedTitle;
        string? renderedSubtitle;

        protected override void Render()
        {
            var progress = this.task.Progress;
            progress.TotalUnitCount = this.Total;
            progress.CompletedUnitCount = this.Completed;

            if (this.renderedTitle != this.Title || this.renderedSubtitle != this.Subtitle)
            {
                this.renderedTitle = this.Title;
                this.renderedSubtitle = this.Subtitle;
                this.task.UpdateTitle(this.Title, this.Subtitle ?? String.Empty);
            }
        }
    }
#endif
}
