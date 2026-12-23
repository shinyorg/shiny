using Android.App;
using Android.App.Job;

namespace Shiny.Jobs;


/// <summary>
/// The <see cref="JobService"/> Android 14+ runs user-initiated jobs in. It only ever runs a job that
/// <see cref="IJobManager.RunUserInitiated{TJob}"/> in this process is waiting on - a job left behind by a
/// process that died is finished immediately.
/// </summary>
[Android.App.Service(
    Permission = "android.permission.BIND_JOB_SERVICE",
    Exported = true
)]
public class ShinyUserInitiatedJobService : JobService
{
    /// <inheritdoc />
    public override bool OnStartJob(JobParameters? @params)
    {
        if (@params == null)
            return false;

        if (!AndroidUserInitiatedJobs.Runs.TryGetValue(@params.JobId, out var run))
            return false;

        return run.StartInJobService(this, @params);
    }


    /// <inheritdoc />
    public override bool OnStopJob(JobParameters? @params)
    {
        if (@params != null && AndroidUserInitiatedJobs.Runs.TryGetValue(@params.JobId, out var run))
        {
            var reason = System.OperatingSystem.IsAndroidVersionAtLeast(31) ? (int)@params.StopReason : 0;
            run.Stop(reason);
        }

        // never rescheduled - the caller awaiting the run gets the cancellation instead
        return false;
    }
}
