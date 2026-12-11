using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shiny.Net.Http;

namespace Shiny.TrimTests;


static class HttpTransferTests
{
    public static TrimTest[] All =>
    [
        new("HTTP transfers: a multipart upload reaches JS with its form data", QueueMultipart),
        new("HTTP transfers: stored transfers are read back", GetTransfers),
        new("HTTP transfers: a completed transfer reaches the delegate", Completed)
    ];


    // what http-transfer.js stores in IndexedDB and hands back from getAll()/get()
    const string Entry = """
        {"identifier":"up-1","uri":"https://example.com/upload","method":"POST","type":"upload","status":"completed",
         "headers":{"Authorization":"Bearer x"},
         "formData":{"fields":{"meta":"{}"},"file":{"name":"file","filename":"photo.jpg"}},
         "bytesTransferred":10,"bytesToTransfer":10,"createdAt":1765411200000,"updatedAt":1765411200000}
        """;


    static FakeJSRuntime CreateJs() => new FakeJSRuntime()
        .HandleImport()
        .Handle("init", "true")
        .Handle("queue", (string?)null)
        .Handle("getAll", $"[{Entry}]")
        .Handle("get", Entry);


    static BrowserHttpTransferManager CreateManager(FakeJSRuntime js, IServiceProvider? services = null) => new(
        js,
        services ?? new ServiceCollection().BuildServiceProvider(),
        new BlazorHttpTransferOptions(),
        NullLogger<BrowserHttpTransferManager>.Instance
    );


    static async Task QueueMultipart()
    {
        var path = Path.Combine(Path.GetTempPath(), $"shiny-trimtest-{Guid.NewGuid():N}.jpg");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);

        try
        {
            var js = CreateJs();
            var manager = CreateManager(js);
            await manager.Queue(new HttpTransferRequest(
                "up-1",
                "https://example.com/upload",
                TransferType.UploadMultipart,
                path,
                HttpContent: new TransferHttpContent("{}") { ContentFormDataName = "meta" }
            ));

            // args: [entry, base64, contentType] - the entry is what the service worker sends from
            using var args = JsonDocument.Parse(js.ArgsOf("queue")!);
            var entry = args.RootElement[0];
            Assert.Equal("up-1", entry.GetProperty("identifier").GetString(), "identifier");
            Assert.True(entry.TryGetProperty("formData", out var form) && form.ValueKind == JsonValueKind.Object, $"formData missing from {entry}");
            Assert.Equal("{}", form.GetProperty("fields").GetProperty("meta").GetString(), "form field");
            Assert.Equal(Path.GetFileName(path), form.GetProperty("file").GetProperty("filename").GetString(), "file name");
        }
        finally
        {
            File.Delete(path);
        }
    }


    static async Task GetTransfers()
    {
        var manager = CreateManager(CreateJs());
        var transfers = await manager.GetTransfers();

        Assert.Equal(1, transfers.Count, "transfers");
        Assert.Equal("up-1", transfers[0].Request.Identifier, "identifier");
        Assert.Equal("Bearer x", transfers[0].Request.Headers?["Authorization"], "header");
    }


    static async Task Completed()
    {
        var recorder = new RecordingTransferDelegate();
        var services = new ServiceCollection().AddSingleton<IHttpTransferDelegate>(recorder).BuildServiceProvider();
        var js = CreateJs();
        var manager = CreateManager(js, services);

        await manager.GetTransfers(); // init passes the DotNetObjectReference
        await js.InvokeDotNet(js.DotNetObjectIdPassedTo("init"), "OnTransferCompleted", """["up-1"]""");

        var completed = Assert.NotNull(recorder.Completed, "completed transfer");
        Assert.Equal("https://example.com/upload", completed.Uri, "uri");
    }


    class RecordingTransferDelegate : IHttpTransferDelegate
    {
        public HttpTransferRequest? Completed { get; private set; }

        public Task OnCompleted(HttpTransferRequest request)
        {
            this.Completed = request;
            return Task.CompletedTask;
        }

        public Task OnError(HttpTransferRequest request, int statusCode, Exception ex) => Task.CompletedTask;
    }
}
