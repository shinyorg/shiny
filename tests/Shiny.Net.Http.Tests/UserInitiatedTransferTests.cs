using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shiny.Extensions.Stores.Repositories;
using Shiny.Jobs;
using Shiny.Net.Http.Infrastructure;
using Shiny.Net.Http.Tests.Fakes;
using Xunit;

namespace Shiny.Net.Http.Tests;


public class UserInitiatedTransferTests
{
    // -------- fakes --------

    sealed class RecordingContext(UserInitiatedJobRequest request) : IUserInitiatedJobContext
    {
        public UserInitiatedJobRequest Request { get; } = request;
        public List<(long Completed, long Total)> Progress { get; } = new();
        public List<(string Title, string? Subtitle)> Text { get; } = new();
        public bool IsStoppedByUser { get; set; }
        public bool IsSystemSupervised { get; set; } = true;

        public void ReportProgress(long completed, long total)
        {
            lock (this.Progress)
                this.Progress.Add((completed, total));
        }

        public void UpdateText(string title, string? subtitle = null)
        {
            lock (this.Text)
                this.Text.Add((title, subtitle));
        }
    }


    /// <summary>A platform that supports user-initiated jobs and runs them in process - or refuses them.</summary>
    sealed class FakeJobManager(IServiceProvider services, bool supported = true)
        : AbstractJobManager(services, NullLogger.Instance, new JobRegistrar(new ServiceCollection()))
    {
        public bool Refuse { get; set; }

        /// <summary>False: the platform accepted the run but runs it in process (iOS continued processing unavailable).</summary>
        public bool Supervised { get; set; } = true;
        public TaskCompletionSource<RecordingContext> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<JobRunResult> Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>The OS stopping the job (iOS expiration, JobScheduler onStopJob).</summary>
        public CancellationTokenSource OsStop { get; } = new();

        public override bool IsUserInitiatedSupported => supported;
        public override Task<AccessState> RequestAccess() => Task.FromResult(AccessState.Available);

        protected override async Task RunUserInitiatedOnPlatform(
            UserInitiatedJobRequest request,
            Func<IUserInitiatedJobContext, CancellationToken, Task> run,
            CancellationToken cancelToken
        )
        {
            if (this.Refuse)
                throw new InvalidOperationException("not in the foreground");

            var context = new RecordingContext(request) { IsSystemSupervised = this.Supervised };
            this.Started.TrySetResult(context);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancelToken, this.OsStop.Token);
            try
            {
                await run(context, linked.Token);
                this.Finished.TrySetResult(new JobRunResult(null, null));
            }
            catch (Exception ex)
            {
                this.Finished.TrySetResult(new JobRunResult(null, ex));
                throw;
            }
        }
    }


    sealed record Harness(
        IServiceProvider Services,
        FakeJobManager Jobs,
        FakeTransferManager Transfers,
        InMemoryRepository Repository
    );


    static Harness Build(bool supported = true)
    {
        var services = new ServiceCollection();
        var transfers = new FakeTransferManager();
        var repo = new InMemoryRepository();
        services.AddSingleton<IHttpTransferManager>(transfers);
        services.AddSingleton<IRepository>(repo);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton(new TransferProgressOptions { MinimumUpdateInterval = TimeSpan.Zero });
        services.AddSingleton<IJobManager>(sp => new FakeJobManager(sp, supported));

        var provider = services.BuildServiceProvider();
        return new Harness(provider, (FakeJobManager)provider.GetRequiredService<IJobManager>(), transfers, repo);
    }


    static HttpTransfer NewTransfer(bool userInitiated = true, string? id = null)
    {
        var request = new HttpTransferRequest(id ?? Guid.NewGuid().ToString(), "https://example.com/big.zip", TransferType.Download, "/tmp/big.zip")
        {
            UserInitiated = userInitiated
        };
        return new HttpTransfer(request, 100, 0, HttpTransferState.Pending, DateTimeOffset.UtcNow);
    }


    static HttpTransferResult Update(HttpTransfer transfer, HttpTransferState status, long transferred = 0, Exception? ex = null)
        => new(transfer.Request, status, new TransferProgress(10, 100, transferred), ex);


    // -------- identifiers --------

    [Theory]
    [InlineData("abc", "transfer.abc")]
    [InlineData("3f2a-11.zip", "transfer.3f2a-11.zip")]
    [InlineData("has space/and:colon", "transfer.has-space-and-colon")]
    [InlineData("ends.", "transfer.ends-")]
    public void JobIdentifier_IsSanitized(string transferId, string expected)
        => Assert.Equal(expected, UserInitiatedTransfers.ToJobIdentifier(transferId));


    [Fact]
    public void JobIdentifier_IsCapped()
        => Assert.True(UserInitiatedTransfers.ToJobIdentifier(new string('x', 500)).Length <= 180);


    // -------- claiming --------

    [Fact]
    public void Claim_OnlyWhenRequestedAndSupported()
    {
        var supported = Build();
        Assert.Null(UserInitiatedTransfers.TryClaim(supported.Services, NewTransfer(userInitiated: false).Request, NullLogger.Instance));

        var unsupported = Build(supported: false);
        Assert.Null(UserInitiatedTransfers.TryClaim(unsupported.Services, NewTransfer().Request, NullLogger.Instance));

        var noJobs = new ServiceCollection().BuildServiceProvider();
        Assert.Null(UserInitiatedTransfers.TryClaim(noJobs, NewTransfer().Request, NullLogger.Instance));
    }


    [Fact]
    public void Claim_IsExclusiveUntilReleased()
    {
        var h = Build();
        var transfer = NewTransfer();

        var jobId = UserInitiatedTransfers.TryClaim(h.Services, transfer.Request, NullLogger.Instance);
        Assert.NotNull(jobId);
        Assert.True(UserInitiatedTransfers.IsClaimed(transfer.Identifier));
        Assert.Equal(transfer.Identifier, UserInitiatedTransfers.GetTransferIdentifier(jobId!));
        Assert.Null(UserInitiatedTransfers.TryClaim(h.Services, transfer.Request, NullLogger.Instance));

        UserInitiatedTransfers.Release(transfer.Identifier, jobId!);
        Assert.False(UserInitiatedTransfers.IsClaimed(transfer.Identifier));
        Assert.Null(UserInitiatedTransfers.GetTransferIdentifier(jobId!));
    }


    // -------- the job --------

    [Fact]
    public async Task Job_MirrorsProgressAndCompletesWithTheTransfer()
    {
        var h = Build();
        var transfer = NewTransfer();
        var unfinished = 0;

        var jobId = UserInitiatedTransfers.TryClaim(h.Services, transfer.Request, NullLogger.Instance)!;
        h.Repository.Insert(transfer);
        UserInitiatedTransfers.Start(h.Services, transfer, jobId, NullLogger.Instance, _ => unfinished++);

        var context = await h.Jobs.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(jobId, context.Request.Identifier);
        Assert.Equal("Downloading queued", context.Request.Title);
        Assert.True(context.Request.RequiresNetwork);

        h.Transfers.Raise(Update(transfer, HttpTransferState.InProgress, 50));
        Assert.Contains((50L, 100L), context.Progress);
        Assert.Equal("Downloading big.zip", context.Text[^1].Title);

        // another transfer's update is ignored
        h.Transfers.Raise(Update(NewTransfer(), HttpTransferState.InProgress, 90));
        Assert.DoesNotContain((90L, 100L), context.Progress);

        h.Repository.Remove<HttpTransfer>(transfer.Identifier);
        h.Transfers.Raise(Update(transfer, HttpTransferState.Completed, 100));

        var result = await h.Jobs.Finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(result.Success);
        await WaitFor(() => !UserInitiatedTransfers.IsClaimed(transfer.Identifier));
        Assert.Equal(0, unfinished);
    }


    [Fact]
    public async Task Job_FailsWhenTheTransferFails()
    {
        var h = Build();
        var transfer = NewTransfer();

        var jobId = UserInitiatedTransfers.TryClaim(h.Services, transfer.Request, NullLogger.Instance)!;
        h.Repository.Insert(transfer);
        UserInitiatedTransfers.Start(h.Services, transfer, jobId, NullLogger.Instance, null);
        await h.Jobs.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        h.Repository.Remove<HttpTransfer>(transfer.Identifier);
        h.Transfers.Raise(Update(transfer, HttpTransferState.Error, ex: new HttpRequestException("500")));

        var result = await h.Jobs.Finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsType<HttpRequestException>(result.Exception);
        await WaitFor(() => !UserInitiatedTransfers.IsClaimed(transfer.Identifier));
    }


    [Fact]
    public async Task RefusedJob_ReleasesClaimAndHandsTransferBack()
    {
        var h = Build();
        h.Jobs.Refuse = true;
        var transfer = NewTransfer();
        var handedBack = new TaskCompletionSource<HttpTransfer>(TaskCreationOptions.RunContinuationsAsynchronously);

        var jobId = UserInitiatedTransfers.TryClaim(h.Services, transfer.Request, NullLogger.Instance)!;
        h.Repository.Insert(transfer);
        UserInitiatedTransfers.Start(h.Services, transfer, jobId, NullLogger.Instance, t => handedBack.TrySetResult(t));

        var back = await handedBack.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(transfer.Identifier, back.Identifier);
        Assert.False(UserInitiatedTransfers.IsClaimed(transfer.Identifier));
    }


    // iOS answered "continued processing unavailable" (simulator, Background App Refresh off) and Shiny.Jobs ran the
    // job in process - the transfer must not stay claimed, or its Live Activity / notification is suppressed with
    // no system UI in its place
    [Fact]
    public async Task UnsupervisedJob_ReleasesClaimAndHandsTransferBack()
    {
        var h = Build();
        h.Jobs.Supervised = false;
        var transfer = NewTransfer();
        var handedBack = new TaskCompletionSource<HttpTransfer>(TaskCreationOptions.RunContinuationsAsynchronously);

        var jobId = UserInitiatedTransfers.TryClaim(h.Services, transfer.Request, NullLogger.Instance)!;
        h.Repository.Insert(transfer);
        UserInitiatedTransfers.Start(h.Services, transfer, jobId, NullLogger.Instance, t => handedBack.TrySetResult(t));

        var back = await handedBack.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(transfer.Identifier, back.Identifier);
        Assert.False(UserInitiatedTransfers.IsClaimed(transfer.Identifier));

        var result = await h.Jobs.Finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(result.Success);

        // the job ended without mirroring anything - later updates belong to the regular progress surfaces
        var context = await h.Jobs.Started.Task;
        h.Transfers.Raise(Update(transfer, HttpTransferState.InProgress, 50));
        Assert.Empty(context.Progress);
    }


    [Fact]
    public async Task CancelledJob_LeavesTransferQueuedAndHandsItBack()
    {
        var h = Build();
        var transfer = NewTransfer();
        var handedBack = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var jobId = UserInitiatedTransfers.TryClaim(h.Services, transfer.Request, NullLogger.Instance)!;
        h.Repository.Insert(transfer);
        UserInitiatedTransfers.Start(h.Services, transfer, jobId, NullLogger.Instance, _ => handedBack.TrySetResult());
        await h.Jobs.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // the app cancels the transfer: the platform reports Canceled - and it is gone from the repository,
        // so nothing is handed back
        h.Repository.Remove<HttpTransfer>(transfer.Identifier);
        h.Transfers.Raise(Update(transfer, HttpTransferState.Canceled));

        var result = await h.Jobs.Finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsAssignableFrom<OperationCanceledException>(result.Exception);
        await WaitFor(() => !UserInitiatedTransfers.IsClaimed(transfer.Identifier));
        await Task.Delay(100);
        Assert.False(handedBack.Task.IsCompleted);
    }


    [Fact]
    public async Task OsStoppedJob_HandsTheTransferBack()
    {
        var h = Build();
        var transfer = NewTransfer();
        var cancelled = 0;
        h.Transfers.OnCancel = _ => cancelled++;
        var handedBack = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var jobId = UserInitiatedTransfers.TryClaim(h.Services, transfer.Request, NullLogger.Instance)!;
        h.Repository.Insert(transfer);
        UserInitiatedTransfers.Start(h.Services, transfer, jobId, NullLogger.Instance, _ => handedBack.TrySetResult());
        await h.Jobs.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // background time ran out / constraints lost - the transfer carries on the regular way
        h.Jobs.OsStop.Cancel();

        await handedBack.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, cancelled);
        Assert.False(UserInitiatedTransfers.IsClaimed(transfer.Identifier));
    }


    [Fact]
    public async Task UserStoppedJob_CancelsTheTransfer()
    {
        var h = Build();
        var transfer = NewTransfer();
        var cancelledId = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Transfers.OnCancel = id =>
        {
            // what the platform managers do: forget the transfer, report Canceled
            h.Repository.Remove<HttpTransfer>(id);
            cancelledId.TrySetResult(id);
        };
        var handedBack = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var jobId = UserInitiatedTransfers.TryClaim(h.Services, transfer.Request, NullLogger.Instance)!;
        h.Repository.Insert(transfer);
        UserInitiatedTransfers.Start(h.Services, transfer, jobId, NullLogger.Instance, _ => handedBack.TrySetResult());
        var context = await h.Jobs.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // the user tapped stop in the system UI
        context.IsStoppedByUser = true;
        h.Jobs.OsStop.Cancel();

        Assert.Equal(transfer.Identifier, await cancelledId.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        var result = await h.Jobs.Finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsAssignableFrom<OperationCanceledException>(result.Exception);
        await WaitFor(() => !UserInitiatedTransfers.IsClaimed(transfer.Identifier));
        await Task.Delay(100);
        Assert.False(handedBack.Task.IsCompleted);
    }


    // -------- progress surfaces + the managed loop --------

    [Fact]
    public void ProgressManager_LeavesClaimedTransfersToTheSystemUi()
    {
        var h = Build();
        var transfers = new FakeTransferManager();
        var renderer = new FakeProgressRenderer();
        var manager = new TransferProgressManager(
            transfers,
            [renderer],
            new TransferProgressOptions { MinimumUpdateInterval = TimeSpan.Zero, MinimumPercentChange = 0 },
            NullLogger<TransferProgressManager>.Instance
        );
        manager.Start();

        var claimed = NewTransfer();
        var jobId = UserInitiatedTransfers.TryClaim(h.Services, claimed.Request, NullLogger.Instance)!;
        try
        {
            transfers.Raise(Update(claimed, HttpTransferState.InProgress, 40));
            Assert.Empty(renderer.Shown);

            var regular = NewTransfer(userInitiated: false);
            transfers.Raise(Update(regular, HttpTransferState.InProgress, 40));
            Assert.Single(renderer.Shown);
        }
        finally
        {
            UserInitiatedTransfers.Release(claimed.Identifier, jobId);
        }
    }


    sealed class StaticDownloadHandler(byte[] content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) });
    }


    [Fact]
    public async Task Process_LoopSkipsClaimedTransfers_AndRunSingleCompletesThem()
    {
        var h = Build();
        var repo = new InMemoryRepository();
        var content = new byte[1024];
        new Random(3).NextBytes(content);
        var process = new HttpClientHttpTransferProcess(
            NullLogger<HttpClientHttpTransferProcess>.Instance,
            repo,
            new FakeConnectivity(),
            new ServiceCollection().BuildServiceProvider(),
            new StubHttpClientFactory(new StaticDownloadHandler(content)),
            TimeSpan.FromMilliseconds(50)
        );

        var path = Path.Combine(Path.GetTempPath(), $"shiny-uidt-{Guid.NewGuid():N}.bin");
        var request = new HttpTransferRequest(Guid.NewGuid().ToString(), "https://localhost/file.bin", TransferType.Download, path) { UserInitiated = true };
        var transfer = new HttpTransfer(request, content.Length, 0, HttpTransferState.Pending, DateTimeOffset.UtcNow);

        var jobId = UserInitiatedTransfers.TryClaim(h.Services, request, NullLogger.Instance)!;
        try
        {
            repo.Insert(transfer);
            Assert.Empty(process.GetLoopTransfers());

            var final = await process.RunSingle(transfer.Identifier, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(HttpTransferState.Completed, final.Status);
            Assert.False(repo.Exists<HttpTransfer>(transfer.Identifier));
            Assert.Equal(content, await File.ReadAllBytesAsync(path));
        }
        finally
        {
            UserInitiatedTransfers.Release(request.Identifier, jobId);
            if (File.Exists(path))
                File.Delete(path);
        }
    }


    [Fact]
    public async Task Process_RunSingleStopsWhenCancelled_LeavingTheTransferQueued()
    {
        var repo = new InMemoryRepository();
        var process = new HttpClientHttpTransferProcess(
            NullLogger<HttpClientHttpTransferProcess>.Instance,
            repo,
            new FakeConnectivity(),
            new ServiceCollection().BuildServiceProvider(),
            new StubHttpClientFactory(new StaticDownloadHandler([])),
            TimeSpan.FromMilliseconds(50)
        );
        var transfer = NewTransfer(userInitiated: true) with { Status = HttpTransferState.Paused };
        repo.Insert(transfer);

        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => process.RunSingle(transfer.Identifier, cancel.Token));
        Assert.True(repo.Exists<HttpTransfer>(transfer.Identifier));
    }


    // -------- persistence --------

    [Fact]
    public void UserInitiated_RoundTripsThroughTheRepositoryJson()
    {
        var transfer = NewTransfer();
        var json = JsonSerializer.Serialize(transfer, ShinyHttpJsonContext.Default.HttpTransfer);
        var back = JsonSerializer.Deserialize(json, ShinyHttpJsonContext.Default.HttpTransfer)!;
        Assert.True(back.Request.UserInitiated);

        var regular = JsonSerializer.Deserialize(
            JsonSerializer.Serialize(NewTransfer(userInitiated: false), ShinyHttpJsonContext.Default.HttpTransfer),
            ShinyHttpJsonContext.Default.HttpTransfer
        )!;
        Assert.False(regular.Request.UserInitiated);
    }


    static async Task WaitFor(Func<bool> predicate)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!predicate())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException();
            await Task.Delay(20);
        }
    }
}
