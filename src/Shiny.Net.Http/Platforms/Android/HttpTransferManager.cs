using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Shiny.Extensions.Stores.Repositories;
using Shiny.Net.Http.Infrastructure;

namespace Shiny.Net.Http;


public class HttpTransferManager(
    AndroidPlatform platform,
    ILogger<HttpClientHttpTransferManager> logger,
    IRepository repository,
    IServiceProvider services
) : IHttpTransferManager, IShinyStartupTask, IDisposable
{
    bool subscribed;

    public void Start()
    {
        if (!this.subscribed)
        {
            HttpClientHttpTransferProcess.ProgressOccurred += this.OnProcessProgress;
            repository.ActionOccurred += this.OnRepoAction;
            this.subscribed = true;
        }

        try
        {
            if (HttpTransferService.IsStarted)
                return;

            var transfers = repository.GetAll<HttpTransfer>();
            if (transfers.Count > 0)
                this.TryStartService();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to auto-start HTTP Transfer Manager");
        }
    }

    public void Dispose()
    {
        if (this.subscribed)
        {
            HttpClientHttpTransferProcess.ProgressOccurred -= this.OnProcessProgress;
            repository.ActionOccurred -= this.OnRepoAction;
            this.subscribed = false;
        }
    }

    void OnProcessProgress(object? sender, HttpTransferResult result)
        => this.UpdateReceived?.Invoke(this, result);

    void OnRepoAction(object? sender, (RepositoryAction Action, Type EntityType, IRepositoryEntity? Entity) x)
    {
        if (x.EntityType != typeof(HttpTransfer) || x.Action == RepositoryAction.Update)
            return;
        this.CountChanged?.Invoke(this, repository.GetAll<HttpTransfer>().Count);
    }


    public Task<IList<HttpTransfer>> GetTransfers()
    {
        var transfers = repository.GetAll<HttpTransfer>().ToList();
        return Task.FromResult<IList<HttpTransfer>>(transfers);
    }


    public async Task<HttpTransfer> Queue(HttpTransferRequest request)
    {
        request.AssertValid();
        long? contentLength = null;
        if (request.Type.IsUpload())
        {
            var file = new FileInfo(request.LocalFilePath);
            if (!file.Exists)
                throw new InvalidOperationException("File to be uploaded does not exist");

            contentLength = file.Length;
        }
        else
        {
            var dir = Path.GetDirectoryName(request.LocalFilePath);
            if (!Directory.Exists(dir))
                throw new InvalidOperationException("Download directory does not exist");
        }

        var transfer = new HttpTransfer(
            request,
            contentLength,
            0,
            HttpTransferState.Pending,
            DateTimeOffset.UtcNow
        );

        // claimed before it is persisted, so a running foreground-service loop never picks it up as well
        var jobId = UserInitiatedTransfers.TryClaim(services, request, logger);
        try
        {
            repository.Insert(transfer);
        }
        catch
        {
            if (jobId != null)
                UserInitiatedTransfers.Release(request.Identifier, jobId);
            throw;
        }

        if (jobId == null)
            this.TryStartService();
        else
            UserInitiatedTransfers.Start(services, transfer, jobId, logger, _ => this.TryStartServiceAfterJob());

        return transfer;
    }


    public Task Cancel(string identifier)
    {
        var transfer = repository.Get<HttpTransfer>(identifier);
        if (transfer != null)
        {
            repository.Remove(transfer);
            repository.RemoveTransferValidator(identifier);

            this.UpdateReceived?.Invoke(this, new(
                transfer.Request,
                HttpTransferState.Canceled,
                TransferProgress.Empty,
                null
            ));
        }
        return Task.CompletedTask;
    }


    public Task Pause(string identifier)
    {
        var transfer = repository.Get<HttpTransfer>(identifier);
        if (transfer != null && IsPausable(transfer.Status))
        {
            // process loop (running in the foreground service) interrupts the in-flight
            // request on this status change without removing the transfer
            var paused = transfer with { Status = HttpTransferState.Paused };
            repository.Set(paused);

            this.UpdateReceived?.Invoke(this, new(
                paused.Request,
                HttpTransferState.Paused,
                new TransferProgress(0, paused.BytesToTransfer, paused.BytesTransferred),
                null
            ));
        }
        return Task.CompletedTask;
    }


    public Task Resume(string identifier)
    {
        var transfer = repository.Get<HttpTransfer>(identifier);
        if (transfer != null && IsPaused(transfer.Status))
        {
            repository.Set(transfer with { Status = HttpTransferState.Pending });
            this.TryStartService();
        }
        return Task.CompletedTask;
    }


    static bool IsPausable(HttpTransferState state)
        => state is HttpTransferState.Pending or HttpTransferState.InProgress or HttpTransferState.PausedByNoNetwork or HttpTransferState.PausedByCostedNetwork;

    static bool IsPaused(HttpTransferState state)
        => state is HttpTransferState.Paused or HttpTransferState.PausedByNoNetwork or HttpTransferState.PausedByCostedNetwork;


    public Task CancelAll()
    {
        repository.Clear<HttpTransfer>();
        repository.ClearTransferValidators();
        return Task.CompletedTask;
    }


    public event EventHandler<int>? CountChanged;
    public event EventHandler<HttpTransferResult>? UpdateReceived;


    // the user-initiated job ended (or was refused) with the transfer still queued - carry on in the foreground
    // service. Android refuses that from the background, in which case the next app start picks it up.
    void TryStartServiceAfterJob()
    {
        try
        {
            this.TryStartService();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not start the transfer foreground service - remaining transfers resume on the next app start");
        }
    }


    void TryStartService()
    {
        if (!HttpTransferService.IsStarted)
            platform.StartService(typeof(HttpTransferService), true);
    }
}
