using System.Net;
using System.Net.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shiny.Net.Http.Infrastructure;
using Shiny.Net.Http.Tests.Fakes;
using Xunit;

namespace Shiny.Net.Http.Tests;


/// <summary>
/// The user-initiated (Android 14+) path of the managed transfer process: <see cref="HttpClientHttpTransferProcess.RunSingle"/>
/// must back off between failed attempts, fail transfers no retry can fix, and stop on CancelAll.
/// </summary>
public class RunSingleRetryTests
{
    sealed class ConnectionFailureHandler : HttpMessageHandler
    {
        int requests;
        public int Requests => Volatile.Read(ref this.requests);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref this.requests);
            throw new HttpRequestException(HttpRequestError.ConnectionError, "connection refused");
        }
    }


    // fails the first request and, while it is still in flight, raises a connectivity change - the wake a resume or
    // the network coming back sends - then succeeds
    sealed class WakeDuringFailureHandler(FakeConnectivity connectivity) : HttpMessageHandler
    {
        int requests;
        public int Requests => Volatile.Read(ref this.requests);
        public TaskCompletionSource SecondRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref this.requests) == 1)
            {
                connectivity.RaiseChanged();
                throw new HttpRequestException(HttpRequestError.ConnectionError, "connection refused");
            }
            this.SecondRequest.TrySetResult();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[16]) });
        }
    }


    static HttpClientHttpTransferProcess CreateProcess(InMemoryRepository repo, HttpMessageHandler handler, TimeSpan interval)
        => new(
            NullLogger<HttpClientHttpTransferProcess>.Instance,
            repo,
            new FakeConnectivity(),
            new ServiceCollection().BuildServiceProvider(),
            new StubHttpClientFactory(handler),
            interval
        );


    [Theory]
    [InlineData(1, 50)]
    [InlineData(2, 100)]
    [InlineData(3, 200)]
    [InlineData(4, 400)]
    public void RetryDelay_DoublesPerFailure(int failures, int expectedMs)
        => Assert.Equal(TimeSpan.FromMilliseconds(expectedMs), HttpClientHttpTransferProcess.GetRetryDelay(TimeSpan.FromMilliseconds(50), failures));


    [Fact]
    public void RetryDelay_IsCapped()
    {
        Assert.Equal(HttpClientHttpTransferProcess.MaxRetryDelay, HttpClientHttpTransferProcess.GetRetryDelay(TimeSpan.FromSeconds(10), 50));
        Assert.Equal(HttpClientHttpTransferProcess.MaxRetryDelay, HttpClientHttpTransferProcess.GetRetryDelay(TimeSpan.FromSeconds(10), int.MaxValue));

        // an interval above the cap is never shortened
        Assert.Equal(TimeSpan.FromMinutes(5), HttpClientHttpTransferProcess.GetRetryDelay(TimeSpan.FromMinutes(5), 3));
    }


    [Fact]
    public async Task ConnectionFailures_BackOffInsteadOfSpinning()
    {
        var repo = new InMemoryRepository();
        var handler = new ConnectionFailureHandler();
        var process = CreateProcess(repo, handler, TimeSpan.FromMilliseconds(50));

        var request = new HttpTransferRequest(Guid.NewGuid().ToString(), "https://localhost/file.bin", TransferType.Download, Path.Combine(Path.GetTempPath(), $"shiny-retry-{Guid.NewGuid():N}.bin"));
        repo.Insert(new HttpTransfer(request, null, 0, HttpTransferState.Pending, DateTimeOffset.UtcNow));

        // 50 + 100 + 200 + 400 ms of backoff: no more than ~5 attempts fit in a second (it was hundreds)
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => process.RunSingle(request.Identifier, cancel.Token));

        Assert.InRange(handler.Requests, 2, 6);
        Assert.Equal(HttpTransferState.PausedByNoNetwork, repo.Get<HttpTransfer>(request.Identifier)!.Status);
    }


    [Fact]
    public async Task MissingUploadFile_FailsTheTransfer()
    {
        var repo = new InMemoryRepository();
        var handler = new ConnectionFailureHandler();
        var process = CreateProcess(repo, handler, TimeSpan.FromMilliseconds(50));

        var missing = Path.Combine(Path.GetTempPath(), $"shiny-missing-{Guid.NewGuid():N}.bin");
        var request = new HttpTransferRequest(Guid.NewGuid().ToString(), "https://localhost/upload", TransferType.UploadRaw, missing);
        repo.Insert(new HttpTransfer(request, 10, 0, HttpTransferState.Pending, DateTimeOffset.UtcNow));

        var final = await process.RunSingle(request.Identifier, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(HttpTransferState.Error, final.Status);
        Assert.IsAssignableFrom<IOException>(final.Exception);
        Assert.False(repo.Exists<HttpTransfer>(request.Identifier));
        Assert.Equal(0, handler.Requests);
    }


    [Fact]
    public async Task MissingTusUploadFile_FailsTheTransfer()
    {
        var repo = new InMemoryRepository();
        var process = CreateProcess(repo, new ConnectionFailureHandler(), TimeSpan.FromMilliseconds(50));

        var missing = Path.Combine(Path.GetTempPath(), $"shiny-missing-{Guid.NewGuid():N}.bin");
        var request = new HttpTransferRequest(Guid.NewGuid().ToString(), "https://localhost/tus", TransferType.UploadTus, missing);
        repo.Insert(new HttpTransfer(request, 10, 0, HttpTransferState.Pending, DateTimeOffset.UtcNow));

        var final = await process.RunSingle(request.Identifier, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(HttpTransferState.Error, final.Status);
        Assert.False(repo.Exists<HttpTransfer>(request.Identifier));
    }


    [Fact]
    public async Task CancelAll_StopsTheActiveTransfer()
    {
        var repo = new InMemoryRepository();
        var content = new byte[64 * 1024];
        var handler = new ControllableDownloadHandler(content, 1024);
        var process = CreateProcess(repo, handler, TimeSpan.FromSeconds(30));

        var path = Path.Combine(Path.GetTempPath(), $"shiny-clear-{Guid.NewGuid():N}.bin");
        var request = new HttpTransferRequest(Guid.NewGuid().ToString(), "https://localhost/file.bin", TransferType.Download, path);
        repo.Insert(new HttpTransfer(request, content.Length, 0, HttpTransferState.Pending, DateTimeOffset.UtcNow));

        var completed = 0;
        EventHandler<HttpTransferResult> onProgress = (_, r) =>
        {
            if (r.Request.Identifier == request.Identifier && r.Status == HttpTransferState.Completed)
                Interlocked.Increment(ref completed);
        };
        HttpClientHttpTransferProcess.ProgressOccurred += onProgress;
        try
        {
            var run = process.RunSingle(request.Identifier, CancellationToken.None);
            await handler.FirstChunkServed.WaitAsync(TimeSpan.FromSeconds(5));

            repo.Clear<HttpTransfer>();

            var final = await run.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(HttpTransferState.Canceled, final.Status);
            Assert.Equal(0, completed);
            Assert.Equal(1, handler.TotalRequestCount);
        }
        finally
        {
            HttpClientHttpTransferProcess.ProgressOccurred -= onProgress;
            if (File.Exists(path))
                File.Delete(path);
        }
    }


    [Fact]
    public async Task Resume_WakesAPausedTransferAtOnce()
    {
        var repo = new InMemoryRepository();
        var content = new byte[2048];
        new Random(5).NextBytes(content);
        var handler = new ControllableDownloadHandler(content, content.Length);
        var process = CreateProcess(repo, handler, TimeSpan.FromSeconds(30));

        var path = Path.Combine(Path.GetTempPath(), $"shiny-wake-{Guid.NewGuid():N}.bin");
        var request = new HttpTransferRequest(Guid.NewGuid().ToString(), "https://localhost/file.bin", TransferType.Download, path);
        var transfer = new HttpTransfer(request, content.Length, 0, HttpTransferState.Paused, DateTimeOffset.UtcNow);
        repo.Insert(transfer);
        try
        {
            var run = process.RunSingle(request.Identifier, CancellationToken.None);
            await Task.Delay(100);
            Assert.False(run.IsCompleted);

            // resumed - without the wake the 30 s poll interval would hold it
            repo.Set(transfer with { Status = HttpTransferState.Pending });
            await handler.FirstChunkServed.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            repo.Remove<HttpTransfer>(request.Identifier);
            if (File.Exists(path))
                File.Delete(path);
        }
    }


    [Fact]
    public async Task WakeDuringAFailedAttempt_RetriesWithoutWaitingOutTheBackoff()
    {
        var repo = new InMemoryRepository();
        var connectivity = new FakeConnectivity();
        var handler = new WakeDuringFailureHandler(connectivity);
        var process = new HttpClientHttpTransferProcess(
            NullLogger<HttpClientHttpTransferProcess>.Instance,
            repo,
            connectivity,
            new ServiceCollection().BuildServiceProvider(),
            new StubHttpClientFactory(handler),
            TimeSpan.FromSeconds(30)
        );

        var path = Path.Combine(Path.GetTempPath(), $"shiny-lostwake-{Guid.NewGuid():N}.bin");
        var request = new HttpTransferRequest(Guid.NewGuid().ToString(), "https://localhost/file.bin", TransferType.Download, path);
        repo.Insert(new HttpTransfer(request, null, 0, HttpTransferState.Pending, DateTimeOffset.UtcNow));
        try
        {
            var run = process.RunSingle(request.Identifier, CancellationToken.None);

            // the wake landed before the backoff wait was set up - it used to be dropped, leaving a 30 s wait
            await handler.SecondRequest.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var final = await run.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(HttpTransferState.Completed, final.Status);
        }
        finally
        {
            repo.Remove<HttpTransfer>(request.Identifier);
            if (File.Exists(path))
                File.Delete(path);
        }
    }


    public static TheoryData<HttpRequestException, bool> ConnectionFailures => new()
    {
        { new HttpRequestException(HttpRequestError.ConnectionError, "refused"), true },
        { new HttpRequestException(HttpRequestError.NameResolutionError, "dns"), true },
        { new HttpRequestException(HttpRequestError.ResponseEnded, "server closed"), true },
        // a connection reset while the request body is being sent
        { new HttpRequestException(HttpRequestError.Unknown, "send failed", new IOException("reset")), true },
        { new HttpRequestException(HttpRequestError.Unknown, "send failed", new System.Net.Sockets.SocketException()), true },
        { new HttpRequestException(HttpRequestError.Unknown, "unknown"), false },
        { new HttpRequestException(HttpRequestError.SecureConnectionError, "tls"), false },
        { new HttpRequestException(HttpRequestError.InvalidResponse, "garbage"), false }
    };


    [Theory]
    [MemberData(nameof(ConnectionFailures))]
    public void ConnectionFailure_Classification(HttpRequestException ex, bool retryable)
        => Assert.Equal(retryable, HttpClientHttpTransferProcess.IsConnectionFailure(ex));
}
