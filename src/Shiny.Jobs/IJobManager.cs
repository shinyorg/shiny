using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;

namespace Shiny.Jobs;


/// <summary>
/// Coordinates registered background jobs and ad-hoc tasks on the host platform.
/// </summary>
public interface IJobManager
{
    /// <summary>
    /// Runs a single registered job by its CLR type.
    /// </summary>
    /// <param name="jobType">The registered <see cref="IJob"/> implementation type.</param>
    /// <param name="cancellationToken">Token used to cancel the running job.</param>
    /// <returns>The job's execution result.</returns>
    Task<JobRunResult> RunJob(Type jobType, CancellationToken cancellationToken = default);
    
    /// <summary>
    /// Force-runs all registered jobs and returns the result for each.
    /// </summary>
    /// <param name="cancelToken">Token used to cancel running jobs.</param>
    /// <param name="runSequentially">When true, jobs run one after another. When false, jobs run concurrently.</param>
    /// <returns>The result of each executed job.</returns>
    Task<IEnumerable<JobRunResult>> RunAll(CancellationToken cancelToken = default, bool runSequentially = false);

    /// <summary>
    /// Gets all currently registered jobs keyed by their CLR type.
    /// </summary>
    IReadOnlyDictionary<Type, JobRegistration> GetJobs();

    /// <summary>
    /// True when this platform runs user-initiated jobs under OS supervision with system progress UI - iOS 26+
    /// (<c>BGContinuedProcessingTask</c>, with <c>&lt;bundle id&gt;.userjob.*</c> permitted in Info.plist) and
    /// Android 14+ (user-initiated data transfer jobs). Everywhere else
    /// <see cref="RunUserInitiated{TJob}"/> still runs the job, in process.
    /// </summary>
    bool IsUserInitiatedSupported => false;

    /// <summary>
    /// Runs a job the user explicitly started so it keeps going after the app is backgrounded, with progress
    /// shown by the OS. Call it while the app is in the foreground - iOS and Android only accept the request
    /// then. Completes when the job finishes.
    /// </summary>
    /// <typeparam name="TJob">The job to run - created for this run with constructor injection, no registration needed.</typeparam>
    /// <param name="request">The identifier and the text shown by the system progress UI.</param>
    /// <param name="cancelToken">Cancels the job (or withdraws it if the OS has not started it yet).</param>
    /// <returns>The run's result. An exception thrown by the job, or its cancellation, is reported here rather than thrown.</returns>
    /// <exception cref="ArgumentException">The request has an invalid identifier or an empty title.</exception>
    /// <exception cref="InvalidOperationException">
    /// The OS refused the request - the app is not in the foreground, the identifier is already running, or the
    /// system could not start it with <see cref="UserInitiatedSubmitStrategy.Fail"/>.
    /// </exception>
    Task<JobRunResult> RunUserInitiated<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TJob>(
        UserInitiatedJobRequest request,
        CancellationToken cancelToken = default
    ) where TJob : class, IUserInitiatedJob
        => throw new NotSupportedException($"{this.GetType().FullName} does not support user-initiated jobs");
}
