using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shiny.Jobs.Infrastructure;

namespace Shiny.Jobs;


/// <summary>
/// Platform-agnostic base implementation of <see cref="IJobManager"/> that handles
/// registration storage, batch execution, and logging.
/// </summary>
public abstract class AbstractJobManager(
    IServiceProvider container,
    ILogger logger,
    JobRegistrar registrar
) : IJobManager
{
    /// <summary>
    /// Logger available to derived implementations.
    /// </summary>
    protected ILogger Log => logger;

    /// <summary>
    /// The registrar that owns the set of registered jobs.
    /// </summary>
    protected JobRegistrar Registrar => registrar;

    /// <summary>
    /// Gets a value indicating whether a job batch is currently running.
    /// </summary>
    public bool IsRunning { get; private set; }

    /// <summary>
    /// Requests the platform permissions required to schedule background jobs.
    /// </summary>
    /// <returns>The resulting access state.</returns>
    public abstract Task<AccessState> RequestAccess();


    /// <inheritdoc />
    public virtual Task<JobRunResult> RunJob(Type jobType, CancellationToken cancellationToken = default)
    {
        if (!registrar.Jobs.TryGetValue(jobType, out var reg))
            throw new InvalidOperationException($"Job '{jobType.FullName}' is not registered");

        return this.RunJob(jobType, reg, cancellationToken);
    }


    /// <inheritdoc />
    public IReadOnlyDictionary<Type, JobRegistration> GetJobs() => registrar.Jobs;


    /// <inheritdoc />
    public async Task<IEnumerable<JobRunResult>> RunAll(CancellationToken cancelToken = default, bool runSequentially = false)
    {
        var list = new List<JobRunResult>();

        if (!this.IsRunning)
        {
            try
            {
                this.IsRunning = true;

                if (runSequentially)
                {
                    foreach (var (type, reg) in registrar.Jobs)
                    {
                        var result = await this
                            .RunJob(type, reg, cancelToken)
                            .ConfigureAwait(false);
                        list.Add(result);
                    }
                }
                else
                {
                    var tasks = registrar.Jobs
                        .Select(kvp => this.RunJob(kvp.Key, kvp.Value, cancelToken))
                        .ToList();

                    await Task.WhenAll(tasks).ConfigureAwait(false);
                    list.AddRange(tasks.Select(x => x.Result));
                }
            }
            catch (Exception ex)
            {
                this.Log.LogError(ex, "Error running job batch");
            }
            finally
            {
                this.IsRunning = false;
            }
        }
        return list;
    }


    readonly ConcurrentDictionary<string, byte> userInitiatedRuns = new(StringComparer.OrdinalIgnoreCase);


    /// <inheritdoc />
    public virtual bool IsUserInitiatedSupported => false;


    /// <inheritdoc />
    public async Task<JobRunResult> RunUserInitiated<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TJob>(
        UserInitiatedJobRequest request,
        CancellationToken cancelToken = default
    ) where TJob : class, IUserInitiatedJob
    {
        request.AssertValid();

        if (!this.userInitiatedRuns.TryAdd(request.Identifier, 0))
            throw new InvalidOperationException($"User-initiated job '{request.Identifier}' is already running");

        var reg = new JobRegistration(typeof(TJob));
        TJob? job = null;
        var started = false;
        try
        {
            job = ActivatorUtilities.CreateInstance<TJob>(container);

            await this
                .RunUserInitiatedOnPlatform(
                    request,
                    (context, token) =>
                    {
                        // anything thrown before the platform hands the work over is a refused submission and
                        // propagates; from here on, failures are the job's and become the result
                        started = true;
                        this.LogJob(JobState.Start, typeof(TJob), reg);
                        return job.Run(context, token);
                    },
                    cancelToken
                )
                .ConfigureAwait(false);

            this.LogJob(JobState.Finish, typeof(TJob), reg);
            return new JobRunResult(reg, null);
        }
        catch (Exception ex) when (started || ex is OperationCanceledException)
        {
            this.LogJob(JobState.Error, typeof(TJob), reg, ex);
            return new JobRunResult(reg, ex);
        }
        finally
        {
            this.userInitiatedRuns.TryRemove(request.Identifier, out _);
            await DisposeJob(job).ConfigureAwait(false);
        }
    }


    /// <summary>
    /// Hands a user-initiated job to the platform. The default runs it in process with no system UI; platforms
    /// with an OS facility (iOS <c>BGContinuedProcessingTask</c>, Android user-initiated jobs) override it.
    /// </summary>
    /// <remarks>
    /// Throw before invoking <paramref name="run"/> when the OS refuses the request - that exception reaches the
    /// caller of <see cref="RunUserInitiated{TJob}"/>. Once <paramref name="run"/> has been invoked, complete with
    /// its outcome.
    /// </remarks>
    /// <param name="request">The validated request.</param>
    /// <param name="run">Runs the job against the context the platform supplies.</param>
    /// <param name="cancelToken">The caller's cancellation.</param>
    protected virtual Task RunUserInitiatedOnPlatform(
        UserInitiatedJobRequest request,
        Func<IUserInitiatedJobContext, CancellationToken, Task> run,
        CancellationToken cancelToken
    )
        => run(new InProcessUserInitiatedJobContext(request), cancelToken);


    static async ValueTask DisposeJob(object? job)
    {
        if (job is IAsyncDisposable asyncDisposable)
            await asyncDisposable.DisposeAsync().ConfigureAwait(false);
        else if (job is IDisposable disposable)
            disposable.Dispose();
    }


    // jobs are singletons, and the foreground timer, the OS scheduler (WorkManager, BGTask) and RunJob/RunAll can
    // all start the same one - the run in progress per job type, so a second start joins it instead of running the
    // job concurrently
    readonly ConcurrentDictionary<Type, Task<JobRunResult>> runningJobs = new();

    // the runs the current async flow is inside of - a job that starts itself (RunJob of its own type, or RunAll)
    // from its own Run would otherwise join its own run and wait for itself forever
    static readonly AsyncLocal<RunFrame?> currentRun = new();
    sealed record RunFrame(AbstractJobManager Manager, Type JobType, Task<JobRunResult> Run, RunFrame? Parent);


    bool IsRunningInThisFlow(Type jobType)
    {
        for (var frame = currentRun.Value; frame != null; frame = frame.Parent)
        {
            if (frame.Manager == this &&
                frame.JobType == jobType &&
                this.runningJobs.TryGetValue(jobType, out var running) &&
                running == frame.Run)
                return true;
        }
        return false;
    }


    internal Task<JobRunResult> RunJob(Type jobType, JobRegistration reg, CancellationToken cancelToken)
    {
        if (this.IsRunningInThisFlow(jobType))
        {
            this.Log.LogWarning("Job '{JobName}' tried to start itself from its own run - skipped", jobType.FullName);
            return Task.FromResult(new JobRunResult(
                reg,
                new InvalidOperationException($"Job '{jobType.FullName}' is already running on this call chain - a job can't run itself from its own Run")
            ));
        }

        var owner = new TaskCompletionSource<JobRunResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var current = this.runningJobs.GetOrAdd(jobType, owner.Task);
        if (current != owner.Task)
            return this.JoinRun(jobType, reg, current, cancelToken);

        return this.RunOwned(jobType, reg, owner, cancelToken);
    }


    async Task<JobRunResult> JoinRun(Type jobType, JobRegistration reg, Task<JobRunResult> running, CancellationToken cancelToken)
    {
        this.Log.LogDebug("Job '{JobName}' is already running - waiting for that run instead of starting another", jobType.FullName);
        try
        {
            return await running.WaitAsync(cancelToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            return new JobRunResult(reg, ex);
        }
    }


    async Task<JobRunResult> RunOwned(Type jobType, JobRegistration reg, TaskCompletionSource<JobRunResult> owner, CancellationToken cancelToken)
    {
        // set inside this async method, so it flows into the job's Run but never back out to the caller
        currentRun.Value = new RunFrame(this, jobType, owner.Task, currentRun.Value);

        JobRunResult result;
        try
        {
            result = await this.Execute(jobType, reg, cancelToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // an overridden LogJob threw - joiners (some wait with no cancellation) must still get an outcome
            owner.TrySetResult(new JobRunResult(reg, ex));
            throw;
        }
        finally
        {
            this.runningJobs.TryRemove(new KeyValuePair<Type, Task<JobRunResult>>(jobType, owner.Task));
        }
        owner.TrySetResult(result);
        return result;
    }


    async Task<JobRunResult> Execute(Type jobType, JobRegistration reg, CancellationToken cancelToken)
    {
        try
        {
            this.LogJob(JobState.Start, jobType, reg);
            var job = (IJob)container.GetRequiredService(jobType);
            await job.Run(cancelToken).ConfigureAwait(false);
            this.LogJob(JobState.Finish, jobType, reg);
            return new JobRunResult(reg, null);
        }
        catch (Exception ex)
        {
            this.LogJob(JobState.Error, jobType, reg, ex);
            return new JobRunResult(reg, ex);
        }
    }

    // Overload for callers that pass only JobRegistration (e.g. ShinyJobWorker)
    internal Task<JobRunResult> RunJob(JobRegistration reg, CancellationToken cancelToken)
        => this.RunJob(reg.JobType, reg, cancelToken);
    

    /// <summary>
    /// Gets all registrations matching a background task category identifier
    /// </summary>
    /// <param name="categoryId">The category identifier from <see cref="GetCategoryId"/></param>
    /// <param name="separateUnmetered">
    /// True where the OS scheduler can require an unmetered network (Android WorkManager) - unmetered jobs then
    /// live in their own "unmetered" categories instead of the "net" ones. Apple has no unmetered constraint and
    /// a fixed set of permitted identifiers, so it keeps unmetered jobs in "net".
    /// </param>
    internal IList<JobRegistration> GetJobsByCategory(string categoryId, bool separateUnmetered = false)
    {
        return categoryId switch
        {
            CategoryPrefix => registrar.Jobs.Values
                .Where(x => !x.DeviceCharging && x.RequiredInternetAccess == InternetAccess.None)
                .ToList(),

            CategoryPrefix + "power" => registrar.Jobs.Values
                .Where(x => x.DeviceCharging && x.RequiredInternetAccess == InternetAccess.None)
                .ToList(),

            CategoryPrefix + "net" => registrar.Jobs.Values
                .Where(x => !x.DeviceCharging && IsNetCategory(x, separateUnmetered))
                .ToList(),

            CategoryPrefix + "powernet" => registrar.Jobs.Values
                .Where(x => x.DeviceCharging && IsNetCategory(x, separateUnmetered))
                .ToList(),

            CategoryPrefix + "unmetered" => registrar.Jobs.Values
                .Where(x => separateUnmetered && !x.DeviceCharging && x.RequiredInternetAccess == InternetAccess.Unmetered)
                .ToList(),

            CategoryPrefix + "powerunmetered" => registrar.Jobs.Values
                .Where(x => separateUnmetered && x.DeviceCharging && x.RequiredInternetAccess == InternetAccess.Unmetered)
                .ToList(),

            _ => new List<JobRegistration>()
        };
    }


    static bool IsNetCategory(JobRegistration reg, bool separateUnmetered) => separateUnmetered
        ? reg.RequiredInternetAccess == InternetAccess.Any
        : reg.RequiredInternetAccess != InternetAccess.None;


    const string CategoryPrefix = "com.shiny.job";

    internal static string GetCategoryId(bool extPower, bool network)
    {
        var id = CategoryPrefix;
        if (extPower)
            id += "power";
        if (network)
            id += "net";
        return id;
    }


    /// <summary>
    /// The unmetered variant of <see cref="GetCategoryId"/> - only used with <c>separateUnmetered</c>.
    /// </summary>
    internal static string GetUnmeteredCategoryId(bool extPower)
        => CategoryPrefix + (extPower ? "power" : String.Empty) + "unmetered";


    /// <summary>
    /// Logs the lifecycle state of a job run. Override to customize logging.
    /// </summary>
    /// <param name="state">The current lifecycle state.</param>
    /// <param name="jobType">The CLR type of the job.</param>
    /// <param name="reg">The registration for the job.</param>
    /// <param name="exception">The exception, if any.</param>
    protected virtual void LogJob(JobState state, Type jobType, JobRegistration reg, Exception? exception = null)
    {
        if (exception == null)
            this.Log.LogInformation(state == JobState.Finish ? "Job '{JobName}' succeeded" : "Job '{JobName}' {State}", jobType.FullName, state);
        else
            this.Log.LogError(exception, "Error running job '{JobName}'", jobType.FullName);
    }
}
