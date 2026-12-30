using System;
using System.Collections.Concurrent;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shiny.Extensions.Stores.Repositories;
using Shiny.Jobs;

namespace Shiny.Net.Http.Infrastructure;


/// <summary>
/// Hands <see cref="HttpTransferRequest.UserInitiated"/> transfers to Shiny.Jobs as user-initiated jobs and
/// tracks which transfers one currently owns ("claimed"). A claimed transfer is skipped by the Android
/// foreground-service loop and by <see cref="TransferProgressManager"/> - the OS progress UI shows it instead.
/// </summary>
static class UserInitiatedTransfers
{
    internal const string JobIdentifierPrefix = "transfer.";
    const int MaxIdentifierLength = 180;

    static readonly ConcurrentDictionary<string, string> transferByJob = new(StringComparer.Ordinal);
    static readonly ConcurrentDictionary<string, string> jobByTransfer = new(StringComparer.InvariantCultureIgnoreCase);


    /// <summary>True while a user-initiated job owns the transfer.</summary>
    internal static bool IsClaimed(string transferIdentifier) => jobByTransfer.ContainsKey(transferIdentifier);


    /// <summary>The transfer a user-initiated job identifier belongs to, or null.</summary>
    internal static string? GetTransferIdentifier(string jobIdentifier)
        => transferByJob.TryGetValue(jobIdentifier, out var id) ? id : null;


    /// <summary>
    /// The user-initiated job identifier for a transfer - Shiny.Jobs (and iOS) only accept letters, digits,
    /// '.', '-' and '_', so anything else becomes '-'.
    /// </summary>
    internal static string ToJobIdentifier(string transferIdentifier)
    {
        var sb = new StringBuilder(JobIdentifierPrefix, JobIdentifierPrefix.Length + transferIdentifier.Length);
        foreach (var c in transferIdentifier)
            sb.Append(IsValidChar(c) ? c : '-');

        if (sb.Length > MaxIdentifierLength)
            sb.Length = MaxIdentifierLength;

        if (sb[^1] == '.')
            sb[^1] = '-';

        return sb.ToString();
    }


    static bool IsValidChar(char c)
        => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '.' or '-' or '_';


    /// <summary>
    /// Claims the transfer for a user-initiated job when it asked for one and this platform runs them under OS
    /// supervision. Call before the transfer is persisted, so the foreground-service loop never sees it unclaimed.
    /// </summary>
    /// <returns>The job identifier to pass to <see cref="Start"/>, or null to run the transfer the regular way.</returns>
    internal static string? TryClaim(IServiceProvider services, HttpTransferRequest request, ILogger logger)
    {
        if (!request.UserInitiated)
            return null;

        var jobManager = services.GetService<IJobManager>();
        if (jobManager == null || !jobManager.IsUserInitiatedSupported)
        {
#if IOS
            // iOS 26 could run it under the system UI - the app asked for it but hasn't set it up, so say how
            if (OperatingSystem.IsIOSVersionAtLeast(26) && !OperatingSystem.IsMacCatalyst())
            {
                logger.LogWarning(
                    "User-initiated transfer '{Identifier}' runs as a regular transfer - add '{Wildcard}' to BGTaskSchedulerPermittedIdentifiers for the system progress UI",
                    request.Identifier,
                    (Foundation.NSBundle.MainBundle.BundleIdentifier ?? "<bundle id>") + ".userjob.*"
                );
                return null;
            }
#endif
            logger.LogDebug("User-initiated jobs are not available here - transfer '{Identifier}' runs as a regular transfer", request.Identifier);
            return null;
        }

        var jobId = ToJobIdentifier(request.Identifier);
        if (!transferByJob.TryAdd(jobId, request.Identifier))
        {
            logger.LogWarning("Another user-initiated transfer maps to '{JobId}' - transfer '{Identifier}' runs as a regular transfer", jobId, request.Identifier);
            return null;
        }
        jobByTransfer[request.Identifier] = jobId;
        return jobId;
    }


    /// <summary>Releases a claim - the transfer goes back to the regular path from its next update on.</summary>
    internal static void Release(string transferIdentifier, string jobIdentifier)
    {
        transferByJob.TryRemove(jobIdentifier, out _);
        jobByTransfer.TryRemove(transferIdentifier, out _);
    }


    /// <summary>
    /// Runs the claimed transfer's user-initiated job in the background of the caller. When the job ends - or
    /// the OS refuses it - with the transfer still queued, the claim is released and <paramref name="onUnfinished"/>
    /// runs so the platform can carry on the regular way.
    /// </summary>
    internal static void Start(
        IServiceProvider services,
        HttpTransfer transfer,
        string jobIdentifier,
        ILogger logger,
        Action<HttpTransfer>? onUnfinished
    )
    {
        var jobManager = services.GetRequiredService<IJobManager>();
        var repository = services.GetRequiredService<IRepository>();
        var (title, subtitle) = BuildText(
            new HttpTransferResult(
                transfer.Request,
                HttpTransferState.Pending,
                new TransferProgress(0, transfer.BytesToTransfer, transfer.BytesTransferred),
                null
            ),
            services.GetService<TransferProgressOptions>(),
            services.GetService<ITransferProgressDelegate>()
        );

        _ = RunJob(jobManager, repository, transfer, jobIdentifier, title, subtitle, logger, onUnfinished);
    }


    static async Task RunJob(
        IJobManager jobManager,
        IRepository repository,
        HttpTransfer transfer,
        string jobIdentifier,
        string title,
        string? subtitle,
        ILogger logger,
        Action<HttpTransfer>? onUnfinished
    )
    {
        try
        {
            var result = await jobManager
                .RunUserInitiated<UserInitiatedTransferJob>(new UserInitiatedJobRequest(
                    jobIdentifier,
                    title,
                    subtitle,
                    RequiresNetwork: true
                ))
                .ConfigureAwait(false);

            if (!result.Success)
                logger.LogInformation(result.Exception, "User-initiated transfer '{Identifier}' ended without completing", transfer.Identifier);
        }
        catch (Exception ex)
        {
            // refused - typically queued while the app was not in the foreground
            logger.LogWarning(ex, "The OS refused user-initiated transfer '{Identifier}' - it continues as a regular transfer", transfer.Identifier);
        }
        finally
        {
            Release(transfer.Identifier, jobIdentifier);
        }

        try
        {
            if (repository.Exists<HttpTransfer>(transfer.Identifier))
                onUnfinished?.Invoke(transfer);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not hand unfinished transfer '{Identifier}' back to the regular transfer path", transfer.Identifier);
        }
    }


    /// <summary>The title and subtitle for the OS progress UI - the same wording as the transfer progress surfaces.</summary>
    internal static (string Title, string? Subtitle) BuildText(
        HttpTransferResult result,
        TransferProgressOptions? options,
        ITransferProgressDelegate? progressDelegate
    )
    {
        var snapshot = new TransferProgressSnapshot([result], result.Status, result.Progress, IsSummary: false);
        var content = TransferProgressContentBuilder.Build(snapshot, options ?? new TransferProgressOptions(), progressDelegate);
        var title = String.IsNullOrWhiteSpace(content.Title) ? "Transferring" : content.Title;
        return (title, content.Body);
    }
}
