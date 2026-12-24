using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Foundation;
using Microsoft.Extensions.Logging;
using Shiny.Hosting;
using Shiny.Extensions.Stores.Repositories;
using Shiny.Net.Http.Infrastructure;

namespace Shiny.Net.Http;


public partial class HttpTransferManager(
    ILogger<HttpClientHttpTransferManager> logger,
    IRepository repository,
    IPlatform platform,
    IServiceProvider services,
    INativeConfigurator? configurator = null
) : 
    NSUrlSessionDownloadDelegate,
    IHttpTransferManager,
    IShinyStartupTask,
    IIosLifecycle.IHandleEventsForBackgroundUrl
{
    Action? completionHandler;
    bool backgroundEventsFinished;
    int pendingDelegateCalls;

    public event EventHandler<int>? CountChanged;
    public event EventHandler<HttpTransferResult>? UpdateReceived;

    bool subscribed;

    public async void Start()
    {
        if (!this.subscribed)
        {
            repository.ActionOccurred += this.OnRepoAction;
            this.subscribed = true;
        }

        try
        {
            var tasks = await this.Session.GetAllTasksAsync();
            foreach (var task in tasks)
            {
                // don't auto-resume transfers the user explicitly paused
                var ht = repository.Get<HttpTransfer>(task.TaskDescription ?? String.Empty);
                if (ht?.Status != HttpTransferState.Paused)
                    task.Resume();
            }

            // a tus upload between chunks (or waiting out a network drop) has no native task - pick it back up
            var running = tasks
                .Select(x => x.TaskDescription)
                .Where(x => x != null)
                .ToHashSet(StringComparer.InvariantCultureIgnoreCase);

            var tusTransfers = repository
                .GetAll<HttpTransfer>()
                .Where(x =>
                    x.Request.Type == TransferType.UploadTus &&
                    x.Status != HttpTransferState.Paused &&
                    !running.Contains(x.Identifier)
                )
                .ToList();

            foreach (var ht in tusTransfers)
                _ = this.ContinueTus(ht.Identifier);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error auto-starting HTTP Transfers");
        }
    }

    void OnRepoAction(object? sender, (RepositoryAction Action, Type EntityType, IRepositoryEntity? Entity) x)
    {
        if (x.EntityType != typeof(HttpTransfer) || x.Action == RepositoryAction.Update)
            return;
        this.CountChanged?.Invoke(this, repository.GetAll<HttpTransfer>().Count);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && this.subscribed)
        {
            repository.ActionOccurred -= this.OnRepoAction;
            this.subscribed = false;
        }
        base.Dispose(disposing);
    }


    string SessionIdentifier => $"{NSBundle.MainBundle.BundleIdentifier}.Shiny";

    NSUrlSession? nsUrlSession;
    public NSUrlSession Session
    {
        get
        {
            if (this.nsUrlSession == null)
            {
                var cfg = NSUrlSessionConfiguration.CreateBackgroundSessionConfiguration(this.SessionIdentifier);
                cfg.HttpMaximumConnectionsPerHost = 2;
                configurator?.Configure(cfg);
                cfg.SessionSendsLaunchEvents = true;
                this.nsUrlSession = NSUrlSession.FromConfiguration(cfg, this, new NSOperationQueue());
            }
            return this.nsUrlSession!;
        }
    }


    public Task<IList<HttpTransfer>> GetTransfers()
    {
        var transfers = repository.GetAll<HttpTransfer>().ToList();
        return Task.FromResult<IList<HttpTransfer>>(transfers);
    }


    public async Task<HttpTransfer> Queue(HttpTransferRequest request)
    {
        request.AssertValid();

        // claimed before the first progress update, so the Live Activity renderer leaves it to the system UI
        var jobId = UserInitiatedTransfers.TryClaim(services, request, logger);
        try
        {
            var transfer = await this.QueueNative(request).ConfigureAwait(false);

            // iOS 26+: the BGContinuedProcessingTask keeps the app running and mirrors this transfer's progress.
            // If iOS refuses it, the background session carries on regardless.
            if (jobId != null)
                UserInitiatedTransfers.Start(services, transfer, jobId, logger, null);

            return transfer;
        }
        catch
        {
            if (jobId != null)
                UserInitiatedTransfers.Release(request.Identifier, jobId);
            throw;
        }
    }


    async Task<HttpTransfer> QueueNative(HttpTransferRequest request)
    {
        try
        {
            if (request.Type == TransferType.UploadTus)
            {
                if (request.HttpContent != null)
                    throw new InvalidOperationException("HttpContent cannot be sent for tus uploads");

                var tus = new HttpTransfer(request, new FileInfo(request.LocalFilePath).Length, 0, HttpTransferState.Pending, DateTimeOffset.UtcNow);
                repository.Insert(tus);
                _ = this.ContinueTus(request.Identifier);
                return tus;
            }

            // the size isn't known until the task reports it - 0 here read as "0 of 0 bytes" (NaN percent)
            long? size = request.Type.IsUpload() ? new FileInfo(request.LocalFilePath).Length : null;
            var transfer = new HttpTransfer(request, size, 0, HttpTransferState.Pending, DateTimeOffset.UtcNow);
            repository.Insert(transfer);

            NSUrlSessionTask task;

            if (request.Type.IsUpload())
            {
                task = await this.CreateUpload(request).ConfigureAwait(false);
            }
            else
            {
                var nativeRequest = request.ToNative();
                configurator?.Configure(nativeRequest, request);
                task = this.Session.CreateDownloadTask(nativeRequest);
                
            }

            task.TaskDescription = request.Identifier;
            task.Resume();

            return transfer;
        }
        catch
        {
            repository.Remove<HttpTransfer>(request.Identifier);
            throw;
        }
    }


    public async Task Cancel(string identifier)
    {
        var task = (await this.Session.GetAllTasksAsync())
            .FirstOrDefault(x => x
                .TaskDescription!
                .Equals(identifier, StringComparison.InvariantCultureIgnoreCase)
            );

        if (task != null)
        {
            task.Cancel();
        }
        else if (repository.Get<HttpTransfer>(identifier) is { Request.Type: TransferType.UploadTus } tus)
        {
            // between tus chunks there is no native task to cancel
            this.OnCancel(tus);
        }
    }


    public async Task Pause(string identifier)
    {
        var ht = repository.Get<HttpTransfer>(identifier);
        if (ht == null)
            return;

        var task = await this.GetTask(identifier).ConfigureAwait(false);

        // NSUrlSessionTask.Suspend stops the task (upload or download) without cancelling it -
        // the native task stays alive and is resumed in place, so uploads are not lost.
        if (task != null && task.State == NSUrlSessionTaskState.Running)
            task.Suspend();

        repository.Set(ht with { Status = HttpTransferState.Paused });
        this.UpdateReceived?.Invoke(this, new(
            ht.Request,
            HttpTransferState.Paused,
            new TransferProgress(0, ht.BytesToTransfer, ht.BytesTransferred),
            null
        ));
    }


    public async Task Resume(string identifier)
    {
        var ht = repository.Get<HttpTransfer>(identifier);
        if (ht == null)
            return;

        var isTus = ht.Request.Type == TransferType.UploadTus;
        if (ht.Status != HttpTransferState.Paused && !(isTus && ht.Status == HttpTransferState.PausedByNoNetwork))
            return;

        var task = await this.GetTask(identifier).ConfigureAwait(false);
        if (task != null && task.State == NSUrlSessionTaskState.Suspended)
        {
            task.Resume();
            repository.Set(ht with { Status = HttpTransferState.InProgress });
        }
        else if (isTus && task == null)
        {
            // paused between chunks - ask the server where it got to and continue
            repository.Set(ht with { Status = HttpTransferState.Pending });
            await this.ContinueTus(identifier).ConfigureAwait(false);
        }
        else
        {
            repository.Set(ht with { Status = HttpTransferState.InProgress });
        }
    }


    async Task<NSUrlSessionTask?> GetTask(string identifier)
        => (await this.Session.GetAllTasksAsync())
            .FirstOrDefault(x => x
                .TaskDescription!
                .Equals(identifier, StringComparison.InvariantCultureIgnoreCase)
            );


    public async Task CancelAll()
    {
        var tasks = await this.Session.GetAllTasksAsync();
        foreach (var task in tasks)
            task.Cancel();

        // tus uploads between chunks have no native task to cancel
        var running = tasks
            .Select(x => x.TaskDescription)
            .Where(x => x != null)
            .ToHashSet(StringComparer.InvariantCultureIgnoreCase);

        var idleTus = repository
            .GetAll<HttpTransfer>()
            .Where(x => x.Request.Type == TransferType.UploadTus && !running.Contains(x.Identifier))
            .ToList();

        foreach (var ht in idleTus)
            this.OnCancel(ht);
    }




    public bool Handle(string sessionIdentifier, Action incomingCompletionHandler)
    {
        if (!this.SessionIdentifier.Equals(sessionIdentifier, StringComparison.InvariantCulture))
            return false;

        _ = this.Session;
        this.backgroundEventsFinished = false;
        this.completionHandler = incomingCompletionHandler;
        return true;
    }


    void Remove(HttpTransfer ht)
    {
        repository.Remove(ht);
        this.TryDeleteUploadTempFile(ht);
    }


    async void OnError(HttpTransfer ht, int statusCode, Exception ex)
    {
        logger.LogError(ex, $"Transfer {ht.Identifier} was completed with error");
        Interlocked.Increment(ref this.pendingDelegateCalls);
        try
        {
            this.Remove(ht);

            await services
                .RunDelegates<IHttpTransferDelegate>(
                    x => x.OnError(ht.Request, statusCode, ex),
                    logger
                );

            this.UpdateReceived?.Invoke(this, new(
                ht.Request,
                HttpTransferState.Error,
                TransferProgress.Empty,
                ex
            ));
        }
        finally
        {
            Interlocked.Decrement(ref this.pendingDelegateCalls);
        }
        this.TryCompleteSession();
    }


    void OnCancel(HttpTransfer ht)
    {
        logger.LogInformation($"Transfer {ht.Identifier} was canceled");
        this.Remove(ht);

        this.UpdateReceived?.Invoke(this, new(
            ht.Request,
            HttpTransferState.Canceled,
            TransferProgress.Empty,
            null
        ));
        this.TryCompleteSession();
    }


    async void OnFinish(HttpTransfer ht)
    {
        Interlocked.Increment(ref this.pendingDelegateCalls);
        try
        {
            this.Remove(ht);
            await services.RunDelegates<IHttpTransferDelegate>(x => x.OnCompleted(ht.Request), logger);

            this.UpdateReceived?.Invoke(this, new(
                ht.Request,
                HttpTransferState.Completed,
                TransferProgress.Empty,
                null
            ));
        }
        finally
        {
            Interlocked.Decrement(ref this.pendingDelegateCalls);
        }
        this.TryCompleteSession();
    }


    async Task<NSUrlSessionTask> CreateUpload(HttpTransferRequest request)
    {
        var httpMethod = request.GetHttpMethod();
        if (httpMethod != HttpMethod.Post && httpMethod != HttpMethod.Put)
            throw new ArgumentException($"Invalid Upload HTTP Verb {request.HttpMethod} - only PUT or POST are valid");
        
        var native = request.ToNative();
        configurator?.Configure(native, request);

        NSUrlSessionUploadTask task = null!;
        if (request.Type == TransferType.UploadMultipart)
        {
            task = await this.UploadAsMultipartRequest(request, native).ConfigureAwait(false);
        }
        else
        {
            if (request.HttpContent != null)
                throw new InvalidOperationException("HttpContent cannot be sent for raw uploads");

            // native.Body = NSData.From
            var fileUrl = NSUrl.CreateFileUrl(request.LocalFilePath, null);
            task = this.Session.CreateUploadTask(native, fileUrl);
        }

        return task;
    }


    async Task<NSUrlSessionUploadTask> UploadAsMultipartRequest(HttpTransferRequest request, NSMutableUrlRequest native)
    {
        var tempPath = platform.GetUploadTempFilePath(request);
        logger.LogInformation("Writing temp form data body to {Path}", tempPath);
        
        var content = new MultipartFormDataContent();

        if (request.HttpContent != null)
        {
            content.Add(
                new StringContent(
                    request.HttpContent.Content,
                    Encoding.GetEncoding(request.HttpContent.Encoding),
                    request.HttpContent.ContentType
                ),
                request.HttpContent.ContentFormDataName ?? "value"
            );
        }
   
        await using (var uploadFile = File.OpenRead(request.LocalFilePath))
        {
            var fileName = Path.GetFileName(request.LocalFilePath);
            
            var innerContent = new StreamContent(uploadFile);
            content.Add(innerContent, request.FileFormDataName, fileName);
            innerContent.Headers.ContentDisposition!.FileNameStar = null;

            await using (var fs = File.Create(tempPath))
                await content.CopyToAsync(fs);
        }

        logger.LogInformation("Form body written");
        native["Content-Type"] = content.Headers.ContentType!.ToString();
        
        var tempFileUrl = NSUrl.CreateFileUrl(tempPath, null);
        var task = this.Session.CreateUploadTask(native, tempFileUrl);
        return task;
    }

    
    void TryDeleteUploadTempFile(HttpTransfer transfer)
    {
        if (!transfer.Request.Type.IsUpload())
            return;

        var path = platform.GetUploadTempFilePath(transfer.Request);

        if (File.Exists(path))
        {
            try
            {
                logger.LogDebug($"Deleting temporary upload file - {transfer.Identifier}");

                // sometimes iOS will hold a file lock a bit longer than it should
                File.Delete(path);
                logger.LogDebug($"Temporary upload file deleted - {transfer.Identifier}");
            }
            catch (Exception ex)
            {
                logger.LogWarning($"Unable to delete temporary upload file - {transfer.Identifier}", ex);
            }
        }
    }


    /// <summary>
    /// Hands iOS its background-session completion handler back once - after the session's events are
    /// delivered (or nothing is left to transfer) and no delegate call is still running, so the app isn't
    /// suspended in the middle of <see cref="IHttpTransferDelegate.OnCompleted"/>.
    /// </summary>
    void TryCompleteSession()
    {
        if (Volatile.Read(ref this.pendingDelegateCalls) > 0)
            return;

        if (!this.backgroundEventsFinished && repository.GetAll<HttpTransfer>().Count > 0)
            return;

        var handler = Interlocked.Exchange(ref this.completionHandler, null);
        if (handler != null)
        {
            this.backgroundEventsFinished = false;

            // UIKit requires the handleEventsForBackgroundURLSession completion handler on the main thread - this
            // runs on the session's delegate queue or after an awaited delegate call
            if (NSThread.IsMain)
                handler.Invoke();
            else
                CoreFoundation.DispatchQueue.MainQueue.DispatchAsync(handler);
        }
    }
}