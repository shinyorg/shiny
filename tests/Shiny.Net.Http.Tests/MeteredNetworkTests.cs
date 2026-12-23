using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shiny.Net.Http.Infrastructure;
using Shiny.Net.Http.Tests.Fakes;
using Xunit;

namespace Shiny.Net.Http.Tests;


/// <summary>
/// The HttpClient transfer loop (Android, Windows, Linux, plain .NET) keys <see cref="HttpTransferRequest.UseMeteredConnection"/>
/// off <see cref="IConnectivity.IsMetered"/>, not off "is this Wi-Fi".
/// </summary>
public class MeteredNetworkTests
{
    static HttpClientHttpTransferProcess CreateProcess(InMemoryRepository repo, FakeConnectivity connectivity, ControllableDownloadHandler handler)
        => new(
            NullLogger<HttpClientHttpTransferProcess>.Instance,
            repo,
            connectivity,
            new ServiceCollection().BuildServiceProvider(),
            new StubHttpClientFactory(handler),
            TimeSpan.FromMilliseconds(50)
        );


    static HttpTransfer NewDownload(string path, long total) => new(
        new HttpTransferRequest(
            Guid.NewGuid().ToString(),
            "https://localhost/file.bin",
            TransferType.Download,
            path,
            UseMeteredConnection: false
        ),
        total,
        0,
        HttpTransferState.Pending,
        DateTimeOffset.UtcNow
    );


    [Fact(DisplayName = "Metered - an unmetered-only transfer waits on metered Wi-Fi (a hotspot)")]
    public async Task MeteredWifi_PausesByCostedNetwork()
    {
        using var handler = new ControllableDownloadHandler(new byte[100], 10);
        var repo = new InMemoryRepository();
        var path = Path.Combine(Path.GetTempPath(), $"shiny-dl-{Guid.NewGuid():N}.bin");
        var connectivity = new FakeConnectivity { ConnectionTypes = Shiny.Net.ConnectionTypes.Wifi, IsMetered = true };

        var transfer = NewDownload(path, 100);
        repo.Insert(transfer);

        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CreateProcess(repo, connectivity, handler).Run(() => done.TrySetResult());
        try
        {
            await Task.Delay(300);
            Assert.Equal(0, handler.TotalRequestCount);
            Assert.Equal(HttpTransferState.PausedByCostedNetwork, repo.Get<HttpTransfer>(transfer.Identifier)!.Status);
        }
        finally
        {
            repo.Clear<HttpTransfer>();
            await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }


    [Fact(DisplayName = "Metered - an unmetered-only transfer starts over unmetered Ethernet")]
    public async Task UnmeteredWired_Starts()
    {
        var full = new byte[2000];
        using var handler = new ControllableDownloadHandler(full, 600);
        var repo = new InMemoryRepository();
        var path = Path.Combine(Path.GetTempPath(), $"shiny-dl-{Guid.NewGuid():N}.bin");
        var connectivity = new FakeConnectivity { ConnectionTypes = Shiny.Net.ConnectionTypes.Wired, IsMetered = false };

        var transfer = NewDownload(path, full.Length);
        repo.Insert(transfer);

        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CreateProcess(repo, connectivity, handler).Run(() => done.TrySetResult());
        try
        {
            await handler.FirstChunkServed.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(handler.TotalRequestCount > 0);
        }
        finally
        {
            repo.Set(repo.Get<HttpTransfer>(transfer.Identifier)! with { Status = HttpTransferState.Paused });
            await Task.Delay(200);
            repo.Clear<HttpTransfer>();
            await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
            try { File.Delete(path); } catch { }
        }
    }
}
