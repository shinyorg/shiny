using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using BackgroundTasks;
using UIKit;

namespace Shiny.Jobs;


public class JobManager(
    IServiceProvider container,
    ILogger<IJobManager> logger,
    JobRegistrar registrar
) : AbstractJobManager(container, logger, registrar), IShinyStartupTask
{
    const string EX_MSG = "Could not register background processing job. Shiny uses background processing when enabled in your info.plist.  Please follow the Shiny readme for Shiny.Core to properly register BGTaskSchedulerPermittedIdentifiers";
    bool registeredSuccessfully = false;

    public void Start()
    {
#if IOS
        // reads the <bundle id>.userjob.* Info.plist entry shared by every user-initiated job (Shiny.Net.Http's
        // user-initiated transfers included) - before the simulator check, BGContinuedProcessingTask is not a
        // scheduled task. Launch handlers are registered per run, for the concrete identifier.
        AppleUserInitiatedJobs.Initialize(this.Log);
#endif

#if IOS || TVOS
        if (ObjCRuntime.Runtime.Arch == ObjCRuntime.Arch.SIMULATOR)
            return;
#endif

        // the job manager is also registered just for user-initiated jobs (AddUserInitiatedJobs, Shiny.Net.Http) -
        // with no scheduled job, an Info.plist without the category identifiers is not a setup error
        if (this.GetJobs().Count == 0 && !AppleUserInitiatedJobs.IsPermittedInInfoPlist(GetCategoryId(false, false)))
        {
            this.Log.LogDebug("No scheduled jobs and no background job identifiers in Info.plist - skipping background job registration");
            return;
        }

        try
        {
            this.RegisterBgTask(GetCategoryId(false, false));
            this.RegisterBgTask(GetCategoryId(true, false));
            this.RegisterBgTask(GetCategoryId(false, true));
            this.RegisterBgTask(GetCategoryId(true, true));
            this.registeredSuccessfully = true;

            foreach (var (_, reg) in this.GetJobs())
                this.ScheduleNative(reg);
        }
        catch (Exception ex)
        {
            this.Log.LogCritical(new Exception(EX_MSG, ex), "Background tasks are not setup properly");
        }
    }


    /// <summary>
    /// True on iOS 26+ when <c>&lt;bundle id&gt;.userjob.*</c> is in <c>BGTaskSchedulerPermittedIdentifiers</c> and iOS
    /// hasn't refused its launch handler. Mac Catalyst and tvOS have no continued processing task.
    /// </summary>
    public override bool IsUserInitiatedSupported
#if IOS
        => AppleUserInitiatedJobs.IsSupported;
#else
        => false;
#endif


    protected override Task RunUserInitiatedOnPlatform(
        UserInitiatedJobRequest request,
        Func<IUserInitiatedJobContext, CancellationToken, Task> run,
        CancellationToken cancelToken
    )
        => AppleUserInitiatedJobs.Run(request, run, this.Log, cancelToken);


    public override Task<AccessState> RequestAccess()
    {
        var result = AccessState.Available;
        if (!UIDevice.CurrentDevice.CheckSystemVersion(13, 0))
            result = AccessState.NotSupported;

#if IOS || TVOS
        else if (ObjCRuntime.Runtime.Arch == ObjCRuntime.Arch.SIMULATOR)
            result = AccessState.NotSupported;
#endif

        else if (!AppleExtensions.HasBackgroundMode("processing"))
            result = AccessState.NotSetup;

        else if (!this.registeredSuccessfully)
            result = AccessState.NotSetup;

        return Task.FromResult(result);
    }


    void RegisterBgTask(string identifier)
    {
        BGTaskScheduler.Shared.Register(
            identifier,
            null,
            async task =>
            {
                // NOTE: the CancellationTokenSource is intentionally NOT disposed via `using`.
                // iOS holds a native reference to the expiration handler below for the lifetime
                // of the task; disposing the CTS while that reference is live causes the native
                // callback to dereference a freed object (SIGSEGV). We dispose only once we know
                // the task has fully completed.
                var cancelSrc = new CancellationTokenSource();

                // iOS gives a very short window after expiration to mark the task complete.
                // SetTaskCompleted must run exactly once - whether the work finished or the OS
                // expired us - otherwise the reclaimed native task becomes a dangling pointer.
                var completed = 0;
                void Complete(bool success)
                {
                    if (Interlocked.Exchange(ref completed, 1) == 0)
                    {
                        task.SetTaskCompleted(success);
                        cancelSrc.Dispose();
                    }
                }

                task.ExpirationHandler = () =>
                {
                    // the work may already have completed (and disposed the source) when iOS expires us
                    if (Volatile.Read(ref completed) == 0)
                    {
                        try
                        {
                            cancelSrc.Cancel();
                        }
                        catch (ObjectDisposedException) { }
                    }
                    Complete(false);
                };

                try
                {
                    var jobs = this.GetJobsByCategory(task.Identifier);

                    // a BGProcessingTaskRequest fires once - submit the next one now, or this category never runs
                    // again until the next cold launch (Start) when iOS ran it inside a still-living process
                    this.Reschedule(jobs);

                    foreach (var job in jobs)
                        await this.RunJob(job, cancelSrc.Token).ConfigureAwait(false);

                    Complete(true);
                }
                catch (Exception ex)
                {
                    this.Log.LogError(ex, "Error running background job batch for '{Identifier}'", task.Identifier);
                    Complete(false);
                }
            }
        );
    }


    void Reschedule(IList<JobRegistration> jobs)
    {
        foreach (var reg in jobs)
        {
            try
            {
                this.ScheduleNative(reg);
            }
            catch (Exception ex)
            {
                this.Log.LogWarning(ex, "Could not reschedule background job '{JobType}'", reg.JobType.FullName);
            }
        }
    }


    void ScheduleNative(JobRegistration reg)
    {
#if IOS || TVOS
        if (ObjCRuntime.Runtime.Arch == ObjCRuntime.Arch.SIMULATOR)
            return;
#endif

        var identifier = GetCategoryId(
            reg.DeviceCharging,
            reg.RequiredInternetAccess != InternetAccess.None
        );
        var request = new BGProcessingTaskRequest(identifier);
        request.RequiresExternalPower = reg.DeviceCharging;
        request.RequiresNetworkConnectivity = reg.RequiredInternetAccess != InternetAccess.None;

        if (!BGTaskScheduler.Shared.Submit(request, out var e))
            throw new InvalidOperationException(e.LocalizedDescription.ToString());
    }
}
