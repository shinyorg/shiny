using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.App.Job;
using Android.Content;
using AndroidX.Core.App;
using Microsoft.Extensions.Logging;
using Shiny.Jobs.Infrastructure;

[assembly: Android.App.UsesPermission("android.permission.RUN_USER_INITIATED_JOBS")]
[assembly: Android.App.UsesPermission(Android.Manifest.Permission.ForegroundService)]

namespace Shiny.Jobs;


/// <summary>
/// Runs user-initiated jobs on Android. Android 14+ (API 34) schedules a user-initiated job
/// (<c>JobInfo.Builder.setUserInitiated</c>) that <see cref="ShinyUserInitiatedJobService"/> runs with its own
/// progress notification. Older versions run the job in process while
/// <see cref="ShinyUserInitiatedJobForegroundService"/> keeps the app in the foreground.
/// </summary>
sealed class AndroidUserInitiatedJobs(AndroidPlatform platform, ILogger logger)
{
    /// <summary>The JobScheduler namespace every user-initiated job is scheduled in, so ids never collide with WorkManager's or the app's.</summary>
    internal const string JobNamespace = "shiny.userjobs";

    internal static readonly ConcurrentDictionary<int, UserInitiatedRun> Runs = new();
    static int nextId = 0x5A1D_0000;

    internal static int NextId() => Interlocked.Increment(ref nextId);


    public bool IsSupported
        => OperatingSystem.IsAndroidVersionAtLeast(34) && this.GetScheduler() is { } scheduler && scheduler.CanRunUserInitiatedJobs();


    public Task Run(
        UserInitiatedJobRequest request,
        Func<IUserInitiatedJobContext, CancellationToken, Task> run,
        CancellationToken cancelToken
    )
    {
        if (this.IsSupported)
            return this.RunUserInitiatedJob(request, run, cancelToken);

        if (!OperatingSystem.IsAndroidVersionAtLeast(34))
            return this.RunInForegroundService(request, run, cancelToken);

        // Android 14+ without RUN_USER_INITIATED_JOBS: a typeless foreground service would throw
        // MissingForegroundServiceTypeException here, so the job just runs in process
        logger.LogWarning("User-initiated jobs are not available (is RUN_USER_INITIATED_JOBS in the merged manifest?) - '{Identifier}' runs in process", request.Identifier);
        return run(new InProcessUserInitiatedJobContext(request), cancelToken);
    }


    JobScheduler? GetScheduler()
    {
        var scheduler = platform.AppContext.GetSystemService(Context.JobSchedulerService) as JobScheduler;
        if (scheduler == null || !OperatingSystem.IsAndroidVersionAtLeast(34))
            return scheduler;

        return scheduler.ForNamespace(JobNamespace);
    }


    async Task RunUserInitiatedJob(
        UserInitiatedJobRequest request,
        Func<IUserInitiatedJobContext, CancellationToken, Task> run,
        CancellationToken cancelToken
    )
    {
        var scheduler = this.GetScheduler()!;
        var jobId = NextId();
        var entry = new UserInitiatedRun(jobId, request, run, platform, logger, cancelToken, systemSupervised: true);
        Runs[jobId] = entry;

        try
        {
            this.Schedule(scheduler, jobId, request);

            logger.LogDebug("Scheduled user-initiated job '{Identifier}' ({JobId})", request.Identifier, jobId);
            using var withdraw = cancelToken.Register(() =>
            {
                // cancelled before JobScheduler started it
                if (!entry.IsStarted)
                {
                    scheduler.Cancel(jobId);
                    entry.SetCanceled();
                }
            });
            await entry.Completion.ConfigureAwait(false);
        }
        finally
        {
            Runs.TryRemove(jobId, out _);

            // finished while JobScheduler held it for a reschedule (it was stopped for lost connectivity) - nothing
            // will take it when it restarts, so withdraw it
            if (entry.IsSuspended)
                TryCancel(scheduler, jobId);

            entry.ReleaseIfNotStarted();
        }
    }


    void Schedule(JobScheduler scheduler, int jobId, UserInitiatedJobRequest request)
    {
        int result;
        try
        {
            result = scheduler.Schedule(this.BuildJobInfo(jobId, request));
        }
        catch (Java.Lang.Exception ex)
        {
            // IllegalArgumentException / IllegalStateException from JobScheduler: a refused submission
            throw new InvalidOperationException($"Android refused user-initiated job '{request.Identifier}': {ex.Message}", ex);
        }

        if (result != JobScheduler.ResultSuccess)
            throw new InvalidOperationException($"Android refused user-initiated job '{request.Identifier}' - it must be started while the app is visible");
    }


    void TryCancel(JobScheduler scheduler, int jobId)
    {
        try
        {
            scheduler.Cancel(jobId);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not withdraw user-initiated job {JobId}", jobId);
        }
    }


    JobInfo BuildJobInfo(int jobId, UserInitiatedJobRequest request)
    {
        var component = new ComponentName(platform.AppContext, Java.Lang.Class.FromType(typeof(ShinyUserInitiatedJobService)));
        if (!request.RequiresNetwork)
        {
            try
            {
                return CreateBuilder(jobId, component).Build()!;
            }
            catch (Java.Lang.IllegalArgumentException ex)
            {
                // Android 14 only allows user-initiated *data transfer* jobs, which must carry a network constraint
                logger.LogDebug(ex, "This Android version requires a network constraint on user-initiated jobs - '{Identifier}' will wait for a network", request.Identifier);
            }
        }
        return CreateBuilder(jobId, component)
            .SetRequiredNetworkType(NetworkType.Any)!
            .Build()!;
    }


    static JobInfo.Builder CreateBuilder(int jobId, ComponentName component)
    {
        var builder = new JobInfo.Builder(jobId, component);
        if (OperatingSystem.IsAndroidVersionAtLeast(34))
        {
            builder.SetUserInitiated(true);
            builder.SetPriority((int)JobPriority.Max); // user-initiated jobs must be max priority
        }
        return builder;
    }


    async Task RunInForegroundService(
        UserInitiatedJobRequest request,
        Func<IUserInitiatedJobContext, CancellationToken, Task> run,
        CancellationToken cancelToken
    )
    {
        var jobId = NextId();
        var entry = new UserInitiatedRun(jobId, request, run, platform, logger, cancelToken, systemSupervised: false);
        Runs[jobId] = entry;
        try
        {
            ShinyUserInitiatedJobForegroundService.TrackAndStart(entry, platform);
            entry.StartInForegroundService();
            await entry.Completion.ConfigureAwait(false);
        }
        finally
        {
            Runs.TryRemove(jobId, out _);
            ShinyUserInitiatedJobForegroundService.UntrackAndStop(entry, platform);
            entry.ReleaseIfNotStarted();
        }
    }
}


/// <summary>
/// One run of a user-initiated job - shared between the job service, the foreground service fallback and the
/// caller awaiting <see cref="Completion"/>.
/// </summary>
sealed class UserInitiatedRun
{
    readonly Func<IUserInitiatedJobContext, CancellationToken, Task> run;
    readonly AndroidPlatform platform;
    readonly ILogger logger;
    readonly CancellationTokenSource cancelSrc;
    readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly object jobSync = new();
    JobService? jobService;
    JobParameters? jobParameters;
    bool suspended;
    bool finished;
    int started;


    public UserInitiatedRun(
        int jobId,
        UserInitiatedJobRequest request,
        Func<IUserInitiatedJobContext, CancellationToken, Task> run,
        AndroidPlatform platform,
        ILogger logger,
        CancellationToken callerToken,
        bool systemSupervised
    )
    {
        this.JobId = jobId;
        this.IsSystemSupervised = systemSupervised;
        this.Request = request;
        this.run = run;
        this.platform = platform;
        this.logger = logger;
        this.cancelSrc = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        this.NotificationId = jobId;
        this.Context = new NotificationContext(this);
    }


    public int JobId { get; }

    /// <summary>True for a JobScheduler user-initiated job, false for the foreground service fallback.</summary>
    public bool IsSystemSupervised { get; }
    public int NotificationId { get; }
    public UserInitiatedJobRequest Request { get; }
    public Task Completion => this.completion.Task;
    public bool IsStarted => Volatile.Read(ref this.started) == 1;
    internal NotificationContext Context { get; }

    /// <summary>Where a rendered notification goes - the job service's SetNotification, or the foreground service.</summary>
    internal Action<Notification>? Post { get; set; }


    public void SetCanceled() => this.completion.TrySetCanceled();


    /// <summary>True while JobScheduler holds the job for a reschedule - stopped for lost connectivity, the run still going.</summary>
    public bool IsSuspended
    {
        get
        {
            lock (this.jobSync)
                return this.suspended;
        }
    }


    /// <summary>
    /// Disposes the run's cancellation source when the run never started (refused, withdrawn, or a failed
    /// foreground-service start) - a started run disposes it itself. Also stops a late start.
    /// </summary>
    public void ReleaseIfNotStarted()
    {
        if (Interlocked.Exchange(ref this.started, 1) == 0)
            this.cancelSrc.Dispose();
    }


    /// <summary>
    /// JobScheduler started the job - post the notification at once (Android requires it within seconds), then run.
    /// A job it restarts after a connectivity stop picks the run that is still going back up.
    /// </summary>
    public bool StartInJobService(JobService service, JobParameters parameters)
    {
        if (this.completion.Task.IsCompleted)
            return false;

        if (Interlocked.Exchange(ref this.started, 1) == 1)
        {
            lock (this.jobSync)
            {
                if (!this.suspended || this.finished)
                    return false;

                this.suspended = false;
                this.AttachJob(service, parameters);
            }
            this.logger.LogInformation("User-initiated job '{Identifier}' was restarted by Android", this.Request.Identifier);
            this.PostCurrent();
            return true;
        }

        lock (this.jobSync)
            this.AttachJob(service, parameters);

        this.PostCurrent();
        this.Execute(this.OnJobServiceRunFinished);
        return true;
    }


    // callers hold jobSync
    void AttachJob(JobService service, JobParameters parameters)
    {
        this.jobService = service;
        this.jobParameters = parameters;
        this.Post = notification =>
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(34))
                service.SetNotification(parameters, this.NotificationId, notification, JobEndNotificationPolicy.Remove);
        };
    }


    void PostCurrent()
    {
        try
        {
            this.Post?.Invoke(this.BuildNotification(ongoing: true));
        }
        catch (Exception ex)
        {
            this.logger.LogDebug(ex, "Failed to post the notification of user-initiated job '{Identifier}'", this.Request.Identifier);
        }
    }


    void OnJobServiceRunFinished()
    {
        JobService? service;
        JobParameters? parameters;
        lock (this.jobSync)
        {
            this.finished = true;
            service = this.suspended ? null : this.jobService;
            parameters = this.jobParameters;
        }

        // while suspended JobScheduler isn't running the job - the caller withdraws the pending reschedule
        if (service != null && parameters != null)
            service.JobFinished(parameters, false);
    }


    public void StartInForegroundService()
    {
        if (Interlocked.Exchange(ref this.started, 1) == 1)
            return;

        this.Post = notification => ShinyUserInitiatedJobForegroundService.Render(this, notification);
        this.Execute(null);
    }


    /// <summary>
    /// JobScheduler stopped the job (user stop from Task Manager, constraints lost, quota). A job that needs a network
    /// and lost it is kept running and rescheduled - JobScheduler starts it again once the network is back, and the
    /// work (a transfer waits out the outage itself) carries on. Any other stop cancels the work.
    /// </summary>
    /// <returns>True to have JobScheduler reschedule the job (the onStopJob return value).</returns>
    public bool Stop(int stopReason)
    {
        this.logger.LogInformation("User-initiated job '{Identifier}' was stopped by Android (reason {Reason})", this.Request.Identifier, stopReason);

        // stop reasons exist from Android 12 (API 31) - the job service passes 0 below that
        if (this.Request.RequiresNetwork && OperatingSystem.IsAndroidVersionAtLeast(31) && stopReason == (int)Android.App.Job.StopReason.ConstraintConnectivity)
        {
            lock (this.jobSync)
            {
                if (!this.finished)
                {
                    this.suspended = true;
                    this.Post = null; // the stopped job's parameters can't take notifications any more
                    this.logger.LogInformation("User-initiated job '{Identifier}' lost its network - waiting for Android to restart it", this.Request.Identifier);
                    return true;
                }
            }
            return false;
        }

        if (OperatingSystem.IsAndroidVersionAtLeast(31) && stopReason == (int)Android.App.Job.StopReason.User)
            this.Context.MarkStoppedByUser();

        try
        {
            this.cancelSrc.Cancel();
        }
        catch (ObjectDisposedException) { }
        return false;
    }


    void Execute(Action? onFinished)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await this.run(this.Context, this.cancelSrc.Token).ConfigureAwait(false);
                this.completion.TrySetResult();
            }
            catch (OperationCanceledException ex)
            {
                this.completion.TrySetCanceled(ex.CancellationToken);
            }
            catch (Exception ex)
            {
                this.completion.TrySetException(ex);
            }
            finally
            {
                try
                {
                    onFinished?.Invoke();
                }
                catch (Exception ex)
                {
                    this.logger.LogWarning(ex, "Failed to finish user-initiated job '{Identifier}'", this.Request.Identifier);
                }
                this.cancelSrc.Dispose();
            }
        });
    }


    internal Notification BuildNotification(bool ongoing)
    {
        var ctx = this.platform.AppContext;
        var channelId = ShinyAndroidForegroundService.NotificationChannelId;
        var manager = NotificationManagerCompat.From(ctx)!;
        if (manager.GetNotificationChannel(channelId) == null)
        {
            var channel = new NotificationChannel(channelId, channelId, NotificationImportance.Default);
            channel.SetShowBadge(false);
            manager.CreateNotificationChannel(channel);
        }

        var builder = new NotificationCompat.Builder(ctx, channelId);
        builder.SetSmallIcon(this.platform.GetNotificationIconResource());
        builder.SetContentTitle(this.Context.Title);
        builder.SetOngoing(ongoing);
        builder.SetOnlyAlertOnce(true);
        builder.SetForegroundServiceBehavior(NotificationCompat.ForegroundServiceImmediate);
        builder.SetCategory(NotificationCompat.CategoryProgress);

        if (this.Context.Subtitle != null)
            builder.SetContentText(this.Context.Subtitle);

        if (this.Context.IsIndeterminate)
            builder.SetProgress(0, 0, true);
        else
            builder.SetProgress(100, (int)Math.Round(100d * this.Context.Completed / this.Context.Total), false);

        var launch = ctx.PackageName == null ? null : ctx.PackageManager?.GetLaunchIntentForPackage(ctx.PackageName);
        if (launch != null)
        {
            builder.SetContentIntent(PendingIntent.GetActivity(
                ctx,
                this.NotificationId,
                launch,
                PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable
            ));
        }
        return builder.Build()!;
    }


    internal sealed class NotificationContext(UserInitiatedRun owner)
        // Android drops notification updates posted faster than a few per second
        : UserInitiatedJobContext(owner.Request, TimeSpan.FromMilliseconds(500))
    {
        public override bool IsSystemSupervised => owner.IsSystemSupervised;

        protected override void Render()
        {
            try
            {
                owner.Post?.Invoke(owner.BuildNotification(ongoing: true));
            }
            catch (Exception ex)
            {
                owner.logger.LogDebug(ex, "Failed to update the notification of user-initiated job '{Identifier}'", owner.Request.Identifier);
            }
        }
    }
}
