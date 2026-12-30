using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shiny.Extensions.Stores.Repositories;
using Shiny.Jobs;

namespace Shiny.Net.Http.Infrastructure;


/// <summary>
/// The user-initiated job behind a <see cref="HttpTransferRequest.UserInitiated"/> transfer. It feeds the
/// transfer's progress to the OS progress UI and finishes with the transfer. On iOS the background
/// <c>NSURLSession</c> still moves the bytes - the job keeps the app running and the system UI current. On
/// Android the job moves the bytes itself, in place of the foreground service. When the user stops the job from the
/// system UI (<see cref="IUserInitiatedJobContext.IsStoppedByUser"/>) the transfer is cancelled; any other stop hands
/// it back to the regular transfer path.
/// </summary>
sealed class UserInitiatedTransferJob(
    IHttpTransferManager manager,
    IRepository repository,
    IServiceProvider services,
    ILogger<UserInitiatedTransferJob> logger
) : IUserInitiatedJob
{
    public async Task Run(IUserInitiatedJobContext context, CancellationToken cancelToken)
    {
        var transferId = UserInitiatedTransfers.GetTransferIdentifier(context.Request.Identifier);
        if (transferId == null)
            return;

        // the OS isn't supervising this run (iOS reported continued processing unavailable - the simulator,
        // Background App Refresh off) - holding the claim would only hide the transfer from its Live Activity /
        // foreground-service notification with no system UI in their place, so end here: the claim is released and
        // the transfer carries on the regular way
        if (!context.IsSystemSupervised)
        {
            logger.LogInformation("The OS is not supervising user-initiated transfer '{Identifier}' - it continues as a regular transfer", transferId);
            return;
        }

        var reporter = new Reporter(
            context,
            services.GetService<TransferProgressOptions>() ?? new TransferProgressOptions(),
            services.GetService<ITransferProgressDelegate>()
        );
        var done = new TaskCompletionSource<HttpTransferResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnUpdate(object? sender, HttpTransferResult result)
        {
            if (String.Equals(result.Request.Identifier, transferId, StringComparison.InvariantCultureIgnoreCase))
            {
                if (result.Status is HttpTransferState.Completed or HttpTransferState.Error or HttpTransferState.Canceled)
                    done.TrySetResult(result);
                else
                    reporter.Report(result);
            }
        }

        manager.UpdateReceived += OnUpdate;
        try
        {
            // it may have finished before the OS started the job
            if (!repository.Exists<HttpTransfer>(transferId))
                return;

            HttpTransferResult final;
            try
            {
#if ANDROID
                final = await services
                    .GetRequiredService<HttpClientHttpTransferProcess>()
                    .RunSingle(transferId, cancelToken)
                    .ConfigureAwait(false);
#else
                final = await done.Task.WaitAsync(cancelToken).ConfigureAwait(false);
#endif
            }
            catch (OperationCanceledException) when (context.IsStoppedByUser)
            {
                // the user tapped stop in the system UI - cancel the transfer rather than let the regular path
                // (iOS background session, Android foreground service) carry on with it
                logger.LogInformation("User-initiated transfer '{Identifier}' was stopped by the user - cancelling it", transferId);
                await CancelTransfer(transferId).ConfigureAwait(false);
                throw;
            }
            Finish(final, reporter, logger);
        }
        finally
        {
            manager.UpdateReceived -= OnUpdate;
        }
    }


    async Task CancelTransfer(string transferId)
    {
        try
        {
            await manager.Cancel(transferId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not cancel user-stopped transfer '{Identifier}'", transferId);
        }
    }


    static void Finish(HttpTransferResult final, Reporter reporter, ILogger logger)
    {
        switch (final.Status)
        {
            case HttpTransferState.Completed:
                reporter.Report(final);
                logger.LogDebug("User-initiated transfer '{Identifier}' completed", final.Request.Identifier);
                break;

            case HttpTransferState.Error:
                // fail the job too, so the system UI shows the failure
                throw new HttpRequestException($"Transfer '{final.Request.Identifier}' failed", final.Exception);

            default:
                throw new OperationCanceledException($"Transfer '{final.Request.Identifier}' was cancelled");
        }
    }


    /// <summary>
    /// Turns transfer updates into progress and text. Progress goes through every time (the context coalesces it);
    /// the text is rebuilt on a state change or once per <see cref="TransferProgressOptions.MinimumUpdateInterval"/>.
    /// </summary>
    sealed class Reporter(IUserInitiatedJobContext context, TransferProgressOptions options, ITransferProgressDelegate? progressDelegate)
    {
        HttpTransferState? lastStatus;
        DateTimeOffset lastText;


        public void Report(HttpTransferResult result)
        {
            var progress = result.Progress;
            if (result.Status == HttpTransferState.Completed && progress.BytesToTransfer is > 0)
                context.ReportProgress(progress.BytesToTransfer.Value, progress.BytesToTransfer.Value);
            else if (progress.IsDeterministic)
                context.ReportProgress(progress.BytesTransferred, progress.BytesToTransfer!.Value);

            var now = DateTimeOffset.UtcNow;
            if (result.Status != this.lastStatus || now - this.lastText >= options.MinimumUpdateInterval)
            {
                this.lastStatus = result.Status;
                this.lastText = now;

                var (title, subtitle) = UserInitiatedTransfers.BuildText(result, options, progressDelegate);
                context.UpdateText(title, subtitle);
            }
        }
    }
}
