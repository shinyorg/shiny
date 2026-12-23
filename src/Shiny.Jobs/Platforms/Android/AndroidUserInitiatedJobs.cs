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
        var entry = new UserInitiatedRun(jobId, request, run, platform, logger, cancelToken);
        Runs[jobId] = entry;

        try
        {
            var info = this.BuildJobInfo(jobId, request);
            if (scheduler.Schedule(info) != JobScheduler.ResultSuccess)
                throw new InvalidOperationException($"Android refused user-initiated job '{request.Identifier}' - it must be started while the app is visible");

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
        catch (Java.Lang.Exception ex)
        {
            // IllegalArgumentException / IllegalStateException from JobScheduler: a refused submission
            throw new InvalidOperationException($"Android refused user-initiated job '{request.Identifier}': {ex.Message}", ex);
        }
        finally
        {
            Runs.TryRemove(jobId, out _);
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
        var entry = new UserInitiatedRun(jobId, request, run, platform, logger, cancelToken);
        Runs[jobId] = entry;
        try
        {
            ShinyUserInitiatedJobForegroundService.Track(entry);
            platform.StartService(typeof(ShinyUserInitiatedJobForegroundService), false);
            entry.StartInForegroundService();
            await entry.Completion.ConfigureAwait(false);
        }
        finally
        {
            Runs.TryRemove(jobId, out _);
            if (ShinyUserInitiatedJobForegroundService.Untrack(entry))
                platform.StopService(typeof(ShinyUserInitiatedJobForegroundService));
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
    int started;


    public UserInitiatedRun(
        int jobId,
        UserInitiatedJobRequest request,
        Func<IUserInitiatedJobContext, CancellationToken, Task> run,
        AndroidPlatform platform,
        ILogger logger,
        CancellationToken callerToken
    )
    {
        this.JobId = jobId;
        this.Request = request;
        this.run = run;
        this.platform = platform;
        this.logger = logger;
        this.cancelSrc = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        this.NotificationId = jobId;
        this.Context = new NotificationContext(this);
    }


    public int JobId { get; }
    public int NotificationId { get; }
    public UserInitiatedJobRequest Request { get; }
    public Task Completion => this.completion.Task;
    public bool IsStarted => Volatile.Read(ref this.started) == 1;
    internal NotificationContext Context { get; }

    /// <summary>Where a rendered notification goes - the job service's SetNotification, or the foreground service.</summary>
    internal Action<Notification>? Post { get; set; }


    public void SetCanceled() => this.completion.TrySetCanceled();


    /// <summary>JobScheduler started the job - post the notification at once (Android requires it within seconds), then run.</summary>
    public bool StartInJobService(JobService service, JobParameters parameters)
    {
        if (Interlocked.Exchange(ref this.started, 1) == 1 || this.completion.Task.IsCompleted)
            return false;

        this.Post = notification =>
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(34))
                service.SetNotification(parameters, this.NotificationId, notification, JobEndNotificationPolicy.Remove);
        };
        this.Post(this.BuildNotification(ongoing: true));

        this.Execute(() => service.JobFinished(parameters, false));
        return true;
    }


    public void StartInForegroundService()
    {
        if (Interlocked.Exchange(ref this.started, 1) == 1)
            return;

        this.Post = notification => ShinyUserInitiatedJobForegroundService.Render(this, notification);
        this.Execute(null);
    }


    /// <summary>JobScheduler stopped the job (user stop from Task Manager, constraints lost, quota) - cancel the work.</summary>
    public void Stop(int stopReason)
    {
        this.logger.LogInformation("User-initiated job '{Identifier}' was stopped by Android (reason {Reason})", this.Request.Identifier, stopReason);
        if (stopReason == (int)Android.App.Job.StopReason.User)
            this.Context.MarkStoppedByUser();

        try
        {
            this.cancelSrc.Cancel();
        }
        catch (ObjectDisposedException) { }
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
