using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Shiny.Extensions.Stores.Repositories;

namespace Shiny.Net.Http.Infrastructure;


public class HttpClientHttpTransferProcess(
    ILogger<HttpClientHttpTransferProcess> logger,
    IRepository repository,
    IConnectivity connectivity,
    IServiceProvider services,
    IHttpClientFactory httpClientFactory,
    TimeSpan? pollInterval = null
)
{
    /// <summary>
    /// Name of the <see cref="IHttpClientFactory"/> client used by the managed transfer loop.
    /// Registered via <c>services.AddHttpClient(...)</c>; apps can call
    /// <c>.ConfigureHttpClient(...)</c>/<c>.ConfigurePrimaryHttpMessageHandler(...)</c> against it.
    /// </summary>
    public const string HttpClientName = "Shiny.Net.Http";

    // HttpClient comes from IHttpClientFactory (handler pooling/lifetime, DI-configurable, and
    // fakeable in tests via a stub factory) - consistent with Shiny.Data.Sync's RestSyncTransport.
    // The inter-pass poll interval stays injectable so the loop can be unit-tested with a short tick.
    readonly HttpClient httpClient = httpClientFactory.CreateClient(HttpClientName);
    readonly TimeSpan loopInterval = pollInterval ?? TimeSpan.FromSeconds(10);

    // Tracks the cancellation source of each in-flight transfer so a pause (repository status
    // flipped to Paused) can interrupt the active request without removing the transfer.
    readonly ConcurrentDictionary<string, CancellationTokenSource> activeTransfers = new();

    public static event EventHandler<HttpTransferResult>? ProgressOccurred;


    public void Run(Action onComplete) => this.Run(onComplete, CancellationToken.None);


    /// <summary>
    /// Runs the transfer loop until no transfers remain, the transfers are cleared, or
    /// <paramref name="cancelToken"/> is cancelled (for example when the hosting Android service is stopped).
    /// </summary>
    public void Run(Action onComplete, CancellationToken cancelToken)
    {
        _ = Task.Run(async () =>
        {
            logger.LogInformation("Starting Transfer Loop");
            using var cancelSrc = CancellationTokenSource.CreateLinkedTokenSource(cancelToken);

            EventHandler<(RepositoryAction Action, Type EntityType, IRepositoryEntity? Entity)> repoHandler = null!;
            repoHandler = (_, x) =>
            {
                if (x.EntityType != typeof(HttpTransfer))
                    return;

                if (x.Action == RepositoryAction.Clear)
                {
                    repository.ActionOccurred -= repoHandler;
                    logger.LogInformation("HTTP Transfers cleared - cancelling all transfers");
                    cancelSrc.Cancel();
                    repository.ClearTransferValidators();
                }
                else if (x.Action == RepositoryAction.Update &&
                         x.Entity is HttpTransfer ht &&
                         ht.Status == HttpTransferState.Paused &&
                         this.activeTransfers.TryGetValue(ht.Identifier, out var transferCancel))
                {
                    logger.StandardInfo(ht.Identifier, "Pausing active transfer");
                    this.PauseActive(ht.Identifier, transferCancel);
                }
            };
            repository.ActionOccurred += repoHandler;
            using var clearSub = new RepoSub(() => repository.ActionOccurred -= repoHandler);

            try
            {
                var transfers = this.GetLoopTransfers();
                while (!cancelSrc.IsCancellationRequested && transfers.Count > 0)
                {
                    logger.LogDebug("Starting Loop");
                    try
                    {
                        await this.RunPass(transfers, cancelSrc.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancelSrc.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        // a failed pass must not end the loop - the queued transfers would wait for the next start
                        logger.LogError(ex, "Error in transfer loop pass");
                    }

                    transfers = this.GetLoopTransfers();
                    if (transfers.Count > 0)
                    {
                        logger.LogDebug("Waiting for loop pass");
                        await this
                            .WaitForNextPass(cancelSrc.Token)
                            .ConfigureAwait(false);
                    }
                }
                logger.LogDebug("All transfers complete");
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error in transfer loop");
            }
            logger.LogDebug("Shutting down HTTP transfer process");
            onComplete();
        });
    }


    async Task RunPass(IReadOnlyList<HttpTransfer> transfers, CancellationToken cancelToken)
    {
        if (!connectivity.IsInternetAvailable())
        {
            logger.LogDebug("Internet Unavailable - Waiting for next pass");
            return;
        }

        var full = !connectivity.IsMetered;
        logger.LogDebug("Internet Available - Unmetered: " + full);

        foreach (var snapshot in transfers)
        {
            // re-read - the snapshot is from the start of the pass, and a transfer paused while an
            // earlier one was running must not be started
            var transfer = repository.Get<HttpTransfer>(snapshot.Identifier);

            if (cancelToken.IsCancellationRequested)
            {
                logger.LogDebug("Transfer Loop cancelled");
            }
            else if (transfer == null)
            {
                logger.LogDebug($"HTTP Transfer {snapshot.Identifier} has been removed");
            }
            else if (transfer.Status == HttpTransferState.Paused)
            {
                logger.LogDebug($"HTTP Transfer {transfer.Identifier} is paused - skipping");
            }
            else if (UserInitiatedTransfers.IsClaimed(transfer.Identifier))
            {
                logger.LogDebug($"HTTP Transfer {transfer.Identifier} is running as a user-initiated job - skipping");
            }
            else if (transfer.Request.UseMeteredConnection || full)
            {
                logger.LogInformation($"Transfer {transfer.Identifier} starting");
                await this.RunTransfer(transfer, cancelToken).ConfigureAwait(false);
            }
            else
            {
                logger.LogDebug($"Transfer {transfer.Identifier} is a metered transfer - waiting for an unmetered connection");
                repository.Set(transfer with
                {
                    Status = HttpTransferState.PausedByCostedNetwork
                });
            }
        }
    }


    Task WaitForNextPass(CancellationToken cancelToken)
        => Task.Delay(this.loopInterval, cancelToken);


    /// <summary>
    /// The transfers the loop is responsible for - everything queued except transfers a user-initiated job
    /// currently owns. The loop ends once this is empty.
    /// </summary>
    internal List<HttpTransfer> GetLoopTransfers() => repository
        .GetAll<HttpTransfer>()
        .Where(x => !UserInitiatedTransfers.IsClaimed(x.Identifier))
        .ToList();


    /// <summary>
    /// Runs one transfer to the end - for a user-initiated job (Android 14+), which moves the bytes in place of the
    /// foreground-service loop. Waits out pauses and network loss the way the loop does.
    /// </summary>
    /// <returns>The terminal result: completed, failed, or cancelled when the transfer was removed.</returns>
    /// <exception cref="OperationCanceledException">The job was stopped - the transfer stays queued.</exception>
    internal async Task<HttpTransferResult> RunSingle(string identifier, CancellationToken cancelToken)
    {
        using var cancelSrc = CancellationTokenSource.CreateLinkedTokenSource(cancelToken);

        // cancelled to cut a wait short when something the wait is for happens (resume, removal, CancelAll, a
        // network change) - replaced for every wait
        CancellationTokenSource? wakeSrc = null;

        // counts every wake, so a wait can tell a wake landed after its turn began but before the wait was set
        // up (during the attempt) - that wake has no wakeSrc to cancel and would otherwise be lost
        var wakes = 0;
        void Wake()
        {
            Interlocked.Increment(ref wakes);
            try
            {
                Volatile.Read(ref wakeSrc)?.Cancel();
            }
            catch (ObjectDisposedException) { }
        }

        EventHandler<(RepositoryAction Action, Type EntityType, IRepositoryEntity? Entity)> repoHandler = (_, x) =>
        {
            if (x.EntityType != typeof(HttpTransfer))
                return;

            if (x.Action == RepositoryAction.Clear)
            {
                // CancelAll - stop the request in flight; the transfer is gone, so the loop below returns Canceled
                if (this.activeTransfers.TryGetValue(identifier, out var clearCancel))
                {
                    logger.StandardInfo(identifier, "HTTP Transfers cleared - cancelling user-initiated transfer");
                    try
                    {
                        clearCancel.Cancel();
                    }
                    catch (ObjectDisposedException) { }
                }
                Wake();
            }
            else if (x.Entity?.Identifier.Equals(identifier, StringComparison.InvariantCultureIgnoreCase) ?? false)
            {
                if (x.Action == RepositoryAction.Update &&
                    x.Entity is HttpTransfer ht &&
                    ht.Status == HttpTransferState.Paused)
                {
                    if (this.activeTransfers.TryGetValue(ht.Identifier, out var transferCancel))
                    {
                        logger.StandardInfo(ht.Identifier, "Pausing active user-initiated transfer");
                        this.PauseActive(ht.Identifier, transferCancel);
                    }
                }
                else if (x.Action == RepositoryAction.Remove || (x.Entity is HttpTransfer { Status: HttpTransferState.Pending }))
                {
                    // removed, or resumed - don't sit out the rest of a wait
                    Wake();
                }
            }
        };
        EventHandler connectivityHandler = (_, _) => Wake();

        repository.ActionOccurred += repoHandler;
        connectivity.Changed += connectivityHandler;
        using var sub = new RepoSub(() =>
        {
            repository.ActionOccurred -= repoHandler;
            connectivity.Changed -= connectivityHandler;
        });

        async Task Wait(TimeSpan delay, int wakesSeen)
        {
            using var waitSrc = CancellationTokenSource.CreateLinkedTokenSource(cancelSrc.Token);
            Volatile.Write(ref wakeSrc, waitSrc);
            try
            {
                // woken since this turn read the transfer - go round again at once
                if (Volatile.Read(ref wakes) != wakesSeen)
                    return;

                await Task.Delay(delay, waitSrc.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancelSrc.Token.IsCancellationRequested)
            {
                // woken early
            }
            finally
            {
                Interlocked.CompareExchange(ref wakeSrc, null, waitSrc);
            }
        }

        HttpTransferRequest? lastRequest = null;
        var failures = 0;
        while (true)
        {
            cancelSrc.Token.ThrowIfCancellationRequested();

            var wakesSeen = Volatile.Read(ref wakes);
            var transfer = repository.Get<HttpTransfer>(identifier);
            if (transfer == null)
                return new HttpTransferResult(lastRequest ?? new HttpTransferRequest(identifier, String.Empty, TransferType.Download, String.Empty), HttpTransferState.Canceled, TransferProgress.Empty, null);

            lastRequest = transfer.Request;
            HttpTransferResult? final = null;

            if (transfer.Status == HttpTransferState.Paused)
            {
                // the user paused it - a retry after the resume starts over with no backoff
                failures = 0;
                await Wait(this.loopInterval, wakesSeen).ConfigureAwait(false);
            }
            else if (!connectivity.IsInternetAvailable())
            {
                await Wait(this.loopInterval, wakesSeen).ConfigureAwait(false);
            }
            else if (!transfer.Request.UseMeteredConnection && connectivity.IsMetered)
            {
                if (transfer.Status != HttpTransferState.PausedByCostedNetwork)
                    repository.Set(transfer with { Status = HttpTransferState.PausedByCostedNetwork });

                await Wait(this.loopInterval, wakesSeen).ConfigureAwait(false);
            }
            else
            {
                final = await this.RunTransfer(transfer, cancelSrc.Token).ConfigureAwait(false);

                // still queued after an attempt: the connection or the server failed while the network looked
                // fine (a user pause or a removal is handled above on the next turn). Retrying at once spins
                // until Android kills the job - back off instead, doubling up to MaxRetryDelay.
                if (final == null && repository.Get<HttpTransfer>(identifier) is { Status: not HttpTransferState.Paused })
                {
                    failures++;
                    var delay = GetRetryDelay(this.loopInterval, failures);
                    logger.StandardInfo(identifier, $"Retrying user-initiated transfer in {delay} (attempt {failures})");
                    await Wait(delay, wakesSeen).ConfigureAwait(false);
                }
            }

            if (final != null)
                return final;
        }
    }


    /// <summary>The longest <see cref="RunSingle"/> waits between two failed attempts.</summary>
    internal static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMinutes(2);


    /// <summary>The wait before retry <paramref name="failures"/>: the poll interval, doubled per failure, capped at <see cref="MaxRetryDelay"/>.</summary>
    internal static TimeSpan GetRetryDelay(TimeSpan interval, int failures)
    {
        var cap = interval > MaxRetryDelay ? interval : MaxRetryDelay;
        var exponent = Math.Clamp(failures - 1, 0, 16);
        var ticks = interval.Ticks * (1L << exponent);
        return ticks <= 0 || ticks > cap.Ticks ? cap : TimeSpan.FromTicks(ticks);
    }


    /// <returns>The terminal result when the transfer completed or failed, null when it is still queued (paused, interrupted, removed).</returns>
    async Task<HttpTransferResult?> RunTransfer(HttpTransfer transfer, CancellationToken cancelToken)
    {
        using var cancelSrc = CancellationTokenSource.CreateLinkedTokenSource(cancelToken);
        this.activeTransfers[transfer.Identifier] = cancelSrc;

        EventHandler<(RepositoryAction Action, Type EntityType, IRepositoryEntity? Entity)> removeHandler = null!;
        removeHandler = (_, x) =>
        {
            if (x.EntityType == typeof(HttpTransfer) &&
                x.Action == RepositoryAction.Remove &&
                transfer.Identifier.Equals(x.Entity!.Identifier))
            {
                repository.ActionOccurred -= removeHandler;
                logger.StandardInfo(transfer.Identifier, "Current transfer has been removed");
                cancelSrc.Cancel();
            }
        };
        repository.ActionOccurred += removeHandler;
        using var repoSub = new RepoSub(() => repository.ActionOccurred -= removeHandler);
        using var activeSub = new RepoSub(() => this.activeTransfers.TryRemove(transfer.Identifier, out _));

        // a pause that landed between the pass reading the transfer and it being registered as active
        // above would otherwise go unnoticed
        var latest = repository.Get<HttpTransfer>(transfer.Identifier);
        if (latest == null || latest.Status == HttpTransferState.Paused)
            return null;

        try
        {
            await this
                .DoRequest(transfer, cancelSrc.Token)
                .ConfigureAwait(false);

            logger.LogInformation("Completing Successful Transfer: " + transfer.Identifier);
            await services
                .RunDelegates<IHttpTransferDelegate>(x => x.OnCompleted(transfer.Request), logger)
                .ConfigureAwait(false);

            var completed = new HttpTransferResult(
                transfer.Request,
                HttpTransferState.Completed,
                new TransferProgress(
                    0,
                    transfer.BytesToTransfer,
                    transfer.BytesTransferred
                ),
                null
            );
            ProgressOccurred?.Invoke(null, completed);
            repository.Remove(transfer);
            repository.RemoveTransferValidator(transfer.Identifier);
            return completed;
        }
        catch (HttpRequestException ex) when (ex.StatusCode == null && (transfer.Request.Type == TransferType.UploadTus || IsConnectionFailure(ex)))
        {
            // no HTTP status means the connection failed, not the server - a tus upload resumes from the
            // server's offset on the next pass, and any other transfer is retried, instead of failing
            this.PauseTransfer(transfer, "Network Disconnected", ex);
        }
        catch (HttpRequestException ex)
        {
            return await this
                .FailTransfer(transfer, ex.StatusCode == null ? 0 : (int)ex.StatusCode, ex)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException)
        {
            // the upload file is gone, or the file can't be read/written - no retry can fix that
            return await this
                .FailTransfer(transfer, 0, ex)
                .ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            this.PauseTransfer(transfer, "Network Disconnected", ex);
        }
#if ANDROID
        catch (Java.Net.SocketException ex)
        {
            this.PauseTransfer(transfer, "Network Disconnected", ex);
        }
#endif
        catch (OperationCanceledException)
        {
            // transfer has been cancelled or removed - a validator saved while the cancel was landing
            // would otherwise outlive it
            if (!repository.Exists<HttpTransfer>(transfer.Identifier))
                repository.RemoveTransferValidator(transfer.Identifier);
        }
        catch (Exception ex)
        {
            this.PauseTransfer(transfer, "Error with transfer - " + ex, ex);
        }
        return null;
    }


    async Task<HttpTransferResult> FailTransfer(HttpTransfer transfer, int statusCode, Exception ex)
    {
        repository.Remove(transfer);
        repository.RemoveTransferValidator(transfer.Identifier);

        logger.LogError(ex, "There was an error processing transfer: " + transfer.Identifier);
        await services
            .RunDelegates<IHttpTransferDelegate>(x => x.OnError(transfer.Request, statusCode, ex), logger)
            .ConfigureAwait(false);

        var failed = new HttpTransferResult(
            transfer.Request,
            HttpTransferState.Error,
            TransferProgress.Empty,
            ex
        );
        ProgressOccurred?.Invoke(null, failed);
        return failed;
    }


    /// <summary>
    /// True when a request failed because the connection did, not the server - worth retrying. A connection reset
    /// while the request body is sent surfaces as <see cref="HttpRequestError.Unknown"/> around an IO error, and a
    /// server that closes before answering as <see cref="HttpRequestError.ResponseEnded"/>.
    /// </summary>
    internal static bool IsConnectionFailure(HttpRequestException ex) => ex.HttpRequestError switch
    {
        HttpRequestError.ConnectionError or
        HttpRequestError.NameResolutionError or
        HttpRequestError.ProxyTunnelError or
        HttpRequestError.ResponseEnded => true,

        HttpRequestError.Unknown => IsIOFailure(ex.InnerException),
        _ => false
    };


    static bool IsIOFailure(Exception? ex) => ex is IOException or System.Net.Sockets.SocketException
#if ANDROID
        or Java.IO.IOException
#endif
        ;


    /// <summary>
    /// Interrupts the request of a transfer that was just paused. A progress tick can read the transfer before the
    /// pause was saved and write it back as InProgress after it - which the next pass would restart - so once the
    /// tick is done, a transfer found InProgress (only progress ticks write that) is put back to Paused.
    /// </summary>
    void PauseActive(string identifier, CancellationTokenSource transferCancel)
    {
        try
        {
            transferCancel.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // transfer already completed - nothing to pause
        }

        HttpTransfer? repaused = null;
        lock (this.progressGate)
        {
            var current = repository.Get<HttpTransfer>(identifier);
            if (current?.Status == HttpTransferState.InProgress)
            {
                repaused = current with { Status = HttpTransferState.Paused };
                try
                {
                    repository.Update(repaused);
                }
                catch (RepositoryException) when (!repository.Exists<HttpTransfer>(identifier))
                {
                    // cancelled meanwhile - don't bring it back
                    repaused = null;
                }
            }
        }

        if (repaused != null)
        {
            ProgressOccurred?.Invoke(null, new HttpTransferResult(
                repaused.Request,
                HttpTransferState.Paused,
                new TransferProgress(0, repaused.BytesToTransfer, repaused.BytesTransferred),
                null
            ));
        }
    }


    void PauseTransfer(HttpTransfer transfer, string reason, Exception exception)
    {
        logger.StandardInfo(transfer.Identifier, reason + $" - {exception}");

        // re-read so state persisted during the attempt (such as a tus upload URL) isn't overwritten,
        // and so a user pause that interrupted the request isn't turned into an automatic retry
        var current = repository.Get<HttpTransfer>(transfer.Identifier);
        if (current != null && current.Status != HttpTransferState.Paused)
        {
            repository.Set(current with
            {
                Status = HttpTransferState.PausedByNoNetwork
            });
        }
    }


    async Task DoRequest(HttpTransfer transfer, CancellationToken cancelToken)
    {
        if (transfer.Request.Type == TransferType.Download)
        {
            await this.DoDownload(transfer, cancelToken).ConfigureAwait(false);
        }
        else if (transfer.Request.Type == TransferType.UploadTus)
        {
            await this.DoTusUpload(transfer, cancelToken).ConfigureAwait(false);
        }
        else
        {
            await this.DoUpload(transfer, cancelToken).ConfigureAwait(false);
        }
    }


    async Task DoUpload(HttpTransfer transfer, CancellationToken cancelToken)
    {
        // uploads are NOT resumable - if a previous attempt left partial state, restart from zero
        var request = transfer.Request;
        var headers = request.Headers?.Select(x => (x.Key, x.Value)).ToArray();

        HttpMethod? httpMethod = null;
        if (request.HttpMethod != null)
            httpMethod = new HttpMethod(request.HttpMethod);

        HttpContent? bodyContent = null;
        var c = transfer.Request.HttpContent;
        if (c != null)
            bodyContent = new StringContent(c.Content, Encoding.UTF8, c.ContentType);

        await this.httpClient.Upload(
            request.Uri,
            request.LocalFilePath,
            request.Type == TransferType.UploadMultipart,
            httpMethod,
            bodyContent,
            request.HttpContent?.ContentFormDataName ?? "value",
            request.FileFormDataName,
            headers,
            x => this.PublishProgress(transfer, x),
            cancelToken
        ).ConfigureAwait(false);
    }


    async Task DoTusUpload(HttpTransfer transfer, CancellationToken cancelToken)
    {
        var request = transfer.Request;
        var uploadLength = new FileInfo(request.LocalFilePath).Length;
        var uploadUri = transfer.TusUploadUri;
        long offset = 0;

        if (uploadUri != null)
        {
            var serverOffset = await TusProtocol
                .GetOffset(this.httpClient, request, uploadUri, cancelToken)
                .ConfigureAwait(false);

            if (serverOffset == null)
            {
                logger.StandardInfo(request.Identifier, "tus upload no longer exists on the server - creating it again");
                uploadUri = null;
            }
            else
            {
                offset = serverOffset.Value;
                logger.StandardInfo(request.Identifier, $"Resuming tus upload from byte {offset}");
            }
        }

        if (uploadUri == null)
        {
            uploadUri = await TusProtocol
                .Create(this.httpClient, request, uploadLength, cancelToken)
                .ConfigureAwait(false);

            logger.StandardInfo(request.Identifier, $"Created tus upload {uploadUri}");
            var current = repository.Get<HttpTransfer>(request.Identifier);
            if (current == null)
                throw new OperationCanceledException("Transfer was removed");

            transfer = current with { TusUploadUri = uploadUri };
            repository.Set(transfer);
        }

        var stop = Stopwatch.StartNew();
        var totalSince = 0L;
        var conflicts = 0;
        this.PublishProgress(transfer, new TransferProgress(0, uploadLength, offset));

        while (offset < uploadLength)
        {
            var chunkStart = offset;
            var chunkSent = 0L;
            var count = TusProtocol.GetChunkLength(request, offset, uploadLength);

            var newOffset = await TusProtocol.Patch(
                this.httpClient,
                request,
                uploadUri,
                offset,
                count,
                sent =>
                {
                    chunkSent += sent;
                    totalSince += sent;
                    if (stop.Elapsed.TotalSeconds > 2)
                    {
                        var bps = Convert.ToInt64(totalSince / stop.Elapsed.TotalSeconds);
                        this.PublishProgress(transfer, new TransferProgress(bps, uploadLength, chunkStart + chunkSent));
                        totalSince = 0;
                        stop.Restart();
                    }
                },
                cancelToken
            ).ConfigureAwait(false);

            if (newOffset == null)
            {
                // 409 - the server's offset differs from ours (e.g. a previous PATCH landed after we gave up on it)
                conflicts++;
                if (conflicts > 3)
                    throw new HttpRequestException("tus server kept rejecting the upload offset", null, HttpStatusCode.Conflict);

                offset = await TusProtocol
                    .GetOffset(this.httpClient, request, uploadUri, cancelToken)
                    .ConfigureAwait(false) ?? throw new HttpRequestException("tus upload no longer exists on the server", null, HttpStatusCode.NotFound);
            }
            else
            {
                conflicts = 0;
                offset = newOffset.Value;
            }
        }
        this.PublishProgress(transfer, new TransferProgress(0, uploadLength, uploadLength));
    }


    async Task DoDownload(HttpTransfer transfer, CancellationToken cancelToken)
    {
        var request = transfer.Request;

        // resumable - but only a file THIS transfer has written to is a partial download. A file that was
        // already at the path before the transfer was queued (an older copy, a cancelled transfer's
        // leftovers) is overwritten; resuming from its length appended the new download onto unrelated bytes.
        long startOffset = 0;
        var partial = new FileInfo(request.LocalFilePath);
        if (partial.Exists && partial.LastWriteTimeUtc >= transfer.CreatedAt.UtcDateTime)
            startOffset = partial.Length;

        // the validator of the file the partial came from - sent as If-Range so a server file that changed
        // since comes back whole (200) instead of as a range of a different file. None stored (a transfer
        // queued before validators were kept, or a server that sent neither) keeps the plain Range resume.
        TransferValidator? validator = null;
        if (startOffset > 0)
        {
            validator = repository.Get<TransferValidator>(request.Identifier);
            logger.StandardInfo(request.Identifier, $"Resuming download from byte {startOffset}" + (validator == null ? "" : " (If-Range)"));
        }

        var response = await this.SendDownloadRequest(request, startOffset, validator, cancelToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && startOffset > 0)
        {
            var serverLength = response.Content.Headers.ContentRange?.Length;
            response.Dispose();

            if (serverLength == startOffset)
            {
                // the file was already complete (the app stopped between the last write and completion)
                logger.StandardInfo(request.Identifier, "Partial download is already complete");
                this.PublishProgress(transfer, new TransferProgress(0, startOffset, startOffset));
                return;
            }

            logger.StandardInfo(request.Identifier, "Server rejected the resume range - restarting download");
            startOffset = 0;
            response = await this.SendDownloadRequest(request, 0, null, cancelToken).ConfigureAwait(false);
        }
        using var responseScope = response;

        // server didn't honor range, or the If-Range validator no longer matches (the file changed) -> start
        // over from byte 0. FileMode.Create below truncates the partial.
        var append = response.StatusCode == HttpStatusCode.PartialContent && startOffset > 0;
        if (!append && startOffset > 0)
        {
            var reason = validator == null
                ? "Server ignored Range header - restarting download"
                : "Server file changed since the download started - restarting download";
            logger.StandardInfo(request.Identifier, reason);
            startOffset = 0;
        }

        response.EnsureSuccessStatusCode();

        // a download starting from byte 0 records the validator of the file it is now writing
        if (!append)
            this.SaveValidator(request.Identifier, response);

        long? totalBytes = null;
        if (response.Content.Headers.ContentLength.HasValue)
        {
            totalBytes = append
                ? startOffset + response.Content.Headers.ContentLength.Value
                : response.Content.Headers.ContentLength.Value;
        }
        else if (response.Content.Headers.ContentRange?.Length != null)
        {
            totalBytes = response.Content.Headers.ContentRange.Length;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(request.LocalFilePath)!);

        using var source = await response.Content.ReadAsStreamAsync(cancelToken).ConfigureAwait(false);
        using var dest = new FileStream(
            request.LocalFilePath,
            append ? FileMode.Append : FileMode.Create,
            FileAccess.Write,
            FileShare.Read
        );

        var buffer = new byte[8192];
        var totalBytesXfer = startOffset;
        var totalSince = 0L;
        var stop = Stopwatch.StartNew();

        // initial progress update so the persisted state reflects the resume offset
        this.PublishProgress(transfer, new TransferProgress(0, totalBytes, totalBytesXfer));

        int bytesRead;
        while ((bytesRead = await source.ReadAsync(buffer, 0, buffer.Length, cancelToken).ConfigureAwait(false)) != 0)
        {
            // bytes already received are always written - a pause landing here would otherwise drop them
            // from the partial file the resume continues from
            await dest.WriteAsync(buffer.AsMemory(0, bytesRead), CancellationToken.None).ConfigureAwait(false);
            totalSince += bytesRead;
            totalBytesXfer += bytesRead;

            if (totalBytes.HasValue && totalBytesXfer == totalBytes.Value)
            {
                stop.Stop();
                this.PublishProgress(transfer, new TransferProgress(0, totalBytes, totalBytesXfer));
            }
            else if (stop.Elapsed.TotalSeconds > 2)
            {
                var bps = Convert.ToInt64(totalSince / stop.Elapsed.TotalSeconds);
                this.PublishProgress(transfer, new TransferProgress(bps, totalBytes, totalBytesXfer));
                totalSince = 0;
                stop.Restart();
            }
        }
    }


    void SaveValidator(string identifier, HttpResponseMessage response)
    {
        // a transfer cancelled while its request was in flight must not leave a validator behind
        if (!repository.Exists<HttpTransfer>(identifier))
            return;

        var validator = TransferValidator.FromResponse(identifier, response);
        if (validator == null)
            repository.RemoveTransferValidator(identifier);
        else
            repository.Set(validator);
    }


    async Task<HttpResponseMessage> SendDownloadRequest(HttpTransferRequest request, long startOffset, TransferValidator? validator, CancellationToken cancelToken)
    {
        using var httpReq = new HttpRequestMessage();
        httpReq.Method = request.HttpMethod != null ? new HttpMethod(request.HttpMethod) : HttpMethod.Get;
        httpReq.RequestUri = new Uri(request.Uri);

        var c = request.HttpContent;
        if (c != null)
            httpReq.Content = new StringContent(c.Content, Encoding.UTF8, c.ContentType);

        if (request.Headers != null)
        {
            foreach (var header in request.Headers)
                httpReq.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        if (startOffset > 0)
        {
            httpReq.Headers.Range = new RangeHeaderValue(startOffset, null);
            var ifRange = validator?.ToIfRange();
            if (ifRange != null)
                httpReq.Headers.IfRange = ifRange;
        }

        return await this.httpClient
            .SendAsync(httpReq, HttpCompletionOption.ResponseHeadersRead, cancelToken)
            .ConfigureAwait(false);
    }


    // serializes the progress read-modify-write against PauseActive's re-assert of a pause
    readonly object progressGate = new();

    void PublishProgress(HttpTransfer transfer, TransferProgress progress)
    {
        // A pause flips the persisted status to Paused while the request is still unwinding.
        // Don't resurrect a paused (or removed) transfer with a late progress tick.
        lock (this.progressGate)
        {
            var current = repository.Get<HttpTransfer>(transfer.Identifier);
            if (current == null || current.Status == HttpTransferState.Paused)
                return;

            // Update, not an upsert: a Cancel removes the transfer outside this gate, and a tick that read it just
            // before must not put the cancelled transfer back for the next pass to restart
            try
            {
                repository.Update(current with
                {
                    Status = HttpTransferState.InProgress,
                    BytesToTransfer = progress.BytesToTransfer,
                    BytesTransferred = progress.BytesTransferred
                });
            }
            catch (RepositoryException) when (!repository.Exists<HttpTransfer>(transfer.Identifier))
            {
                return;
            }
        }

        ProgressOccurred?.Invoke(null, new HttpTransferResult(
            transfer.Request,
            HttpTransferState.InProgress,
            progress,
            null
        ));
    }


}
