using System.Collections.Generic;
using System.Linq;
using Android.App;
using Android.Content;
using AndroidX.Core.App;

namespace Shiny.Jobs;


/// <summary>
/// Keeps the app in the foreground while user-initiated jobs run on Android 13 and lower, where there are no
/// user-initiated jobs. The notification shows the most recently updated job.
/// </summary>
/// <remarks>
/// Declared without a <c>foregroundServiceType</c> - none is needed below Android 14, and it is never started on
/// Android 14+ (user-initiated jobs run in <see cref="ShinyUserInitiatedJobService"/> there), so it adds no
/// Google Play foreground-service declaration to the app.
/// </remarks>
[Android.App.Service(Enabled = true, Exported = false)]
public class ShinyUserInitiatedJobForegroundService : ShinyAndroidForegroundService
{
    static readonly object sync = new();
    static readonly List<UserInitiatedRun> runs = new();
    static UserInitiatedRun? latest;
    static ShinyUserInitiatedJobForegroundService? current;


    // Tracking and the service start/stop intent go out under one lock: otherwise a run finishing could see no run
    // left and send its stop after another run's start, stopping the service while that run is still going.
    internal static void TrackAndStart(UserInitiatedRun run, AndroidPlatform platform)
    {
        lock (sync)
        {
            runs.Add(run);
            latest = run;
            platform.StartService(typeof(ShinyUserInitiatedJobForegroundService), false);
        }
    }


    /// <summary>Stops tracking the run, and stops the service when no run is left.</summary>
    internal static void UntrackAndStop(UserInitiatedRun run, AndroidPlatform platform)
    {
        lock (sync)
        {
            if (!runs.Remove(run))
                return;

            if (latest == run)
                latest = runs.LastOrDefault();

            if (runs.Count == 0)
                platform.StopService(typeof(ShinyUserInitiatedJobForegroundService));
        }
    }


    internal static void Render(UserInitiatedRun run, Notification notification)
    {
        ShinyUserInitiatedJobForegroundService? service;
        lock (sync)
        {
            latest = run;
            service = current;
        }
        if (service == null)
            return;

        notification.Flags |= NotificationFlags.ForegroundService;
        NotificationManagerCompat
            .From(service.Platform.AppContext)!
            .Notify(service.NotificationId, notification);
    }


    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (intent?.Action != AndroidPlatform.ActionServiceStop)
            return base.OnStartCommand(intent, flags, startId);

        // The stop goes out when the last run finishes, but another run may have started since: stopSelf() would
        // then take the service down along with that run's pending start. Decide under the lock and hold it through
        // the stop, so a run tracked after the check sends its start once the service is down and starts it again.
        lock (sync)
        {
            if (runs.Count > 0)
                return StartCommandResult.RedeliverIntent;

            return base.OnStartCommand(intent, flags, startId);
        }
    }


    protected override NotificationCompat.Builder CreateNotificationBuilder()
    {
        UserInitiatedRun? run;
        lock (sync)
            run = latest;

        var builder = base.CreateNotificationBuilder();
        if (run != null)
        {
            builder.SetContentTitle(run.Context.Title);
            builder.SetContentText(run.Context.Subtitle);
            builder.SetProgress(0, 0, true);
        }
        return builder;
    }


    protected override void OnStart(Intent? intent)
    {
        bool orphaned;
        lock (sync)
        {
            current = this;
            orphaned = runs.Count == 0;
        }

        // Android re-created the service after the process died - the jobs it was showing died with it
        if (orphaned)
            this.Stop();
    }


    protected override void OnStop()
    {
        lock (sync)
        {
            if (current == this)
                current = null;
        }
    }
}
