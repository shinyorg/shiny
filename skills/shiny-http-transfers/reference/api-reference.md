# Shiny HTTP Transfers - API Reference

## Installation

```xml
<PackageReference Include="Shiny.Net.Http" Version="4.0.0" />
```

## Namespace

```csharp
using Shiny.Net.Http;
```

The DI registration extension method is in the `Shiny` namespace:

```csharp
using Shiny;
```

---

## DI Registration

```csharp
public static class HttpTransferServiceCollectionExtensions
{
    // Platform-aware registration for iOS/Android/Windows.
    // Registers IHttpTransferManager, the delegate, HttpTransferMonitor, and platform infrastructure.
    public static IServiceCollection AddHttpTransfers<TDelegate>(this IServiceCollection services)
        where TDelegate : class, IHttpTransferDelegate;

    // Explicit registration for Linux, macOS server, and other plain .NET hosts.
    // Registers HttpClientHttpTransferManager + HttpClientHttpTransferProcess (managed HttpClient loop).
    // Requires an IConnectivity implementation to be registered separately.
    public static IServiceCollection AddHttpClientTransfers<TDelegate>(this IServiceCollection services)
        where TDelegate : class, IHttpTransferDelegate;
}
```

---

## Interfaces

### IHttpTransferManager

The primary service for queuing, tracking, and cancelling background HTTP transfers.

```csharp
public interface IHttpTransferManager
{
    // Gets all pending and active transfers
    Task<IList<HttpTransfer>> GetTransfers();

    // Queues a new HTTP transfer for background execution
    Task<HttpTransfer> Queue(HttpTransferRequest request);

    // Cancels and removes a transfer by identifier
    Task Cancel(string identifier);

    // Pauses a transfer WITHOUT cancelling it (stays queued, reports HttpTransferState.Paused).
    // Downloads resume from where they left off; uploads restart from the beginning on resume.
    Task Pause(string identifier);

    // Resumes a transfer previously paused with Pause(...)
    Task Resume(string identifier);

    // Cancels and removes all pending and active transfers
    Task CancelAll();

    // Raised whenever the active transfer count changes
    event EventHandler<int> CountChanged;

    // Raised whenever a transfer emits a progress or completion update
    event EventHandler<HttpTransferResult> UpdateReceived;
}
```

### IHttpTransferDelegate

Delegate that receives HTTP transfer lifecycle events. Register your implementation via `AddHttpTransfers<TDelegate>()`.

```csharp
public interface IHttpTransferDelegate
{
    // Called when a transfer encounters an error
    // statusCode is the HTTP status code, or 0 for non-HTTP errors
    Task OnError(HttpTransferRequest request, int statusCode, Exception ex);

    // Called when a transfer completes successfully
    Task OnCompleted(HttpTransferRequest request);
}
```

### INativeConfigurator (Apple/iOS only)

Optional interface to customize native Apple NSUrlSession configuration and request objects. Register in DI to use.

```csharp
// Platform: iOS only
// Namespace: Shiny.Net.Http
public interface INativeConfigurator
{
    // Configures the NSUrlSession configuration used for background transfers
    void Configure(NSUrlSessionConfiguration configuration);

    // Configures a native URL request before it is sent
    void Configure(NSMutableUrlRequest nativeRequest, HttpTransferRequest request);
}
```

---

## Enums

### TransferType

```csharp
public enum TransferType
{
    UploadMultipart,  // Upload as multipart/form-data
    UploadRaw,        // Upload the file body directly (raw stream)
    Download,          // Download a file
    UploadTus          // Resumable upload via the tus protocol - Uri is the server's creation endpoint
}
```

### HttpTransferState

```csharp
public enum HttpTransferState
{
    Unknown,
    Pending,
    Paused,
    PausedByNoNetwork,
    PausedByCostedNetwork,
    InProgress,
    Error,
    Canceled,
    Completed
}
```

---

## Records and Models

### HttpTransferRequest

The configuration for a background HTTP transfer.

```csharp
public record HttpTransferRequest(
    string Identifier,                          // Unique identifier for the transfer
    string Uri,                                 // The remote URI to upload to or download from
    TransferType Type,                          // Upload or download
    string LocalFilePath,                       // Local file path (source for uploads, destination for downloads)
    bool UseMeteredConnection = true,           // Whether to allow metered/cellular connections
    TransferHttpContent? HttpContent = null,    // Optional body content for uploads
    IDictionary<string, string>? Headers = null // Optional HTTP headers
)
{
    // Override the HTTP method (defaults to GET for downloads, POST for uploads)
    public string? HttpMethod { get; set; }

    // The form data field name for the file in multipart uploads (default: "file")
    public string FileFormDataName { get; set; } = "file";

    // tus only - Upload-Metadata sent when the upload is created (values are base64-encoded for you)
    public IDictionary<string, string>? TusMetadata { get; set; }

    // tus only - max bytes per PATCH; null sends the rest of the file in one request
    public long? TusChunkSize { get; set; }

    // A transfer the user started and is waiting on (default false). iOS 26+: runs under a
    // BGContinuedProcessingTask with system progress UI; Android 14+: a user-initiated data transfer job with its
    // own notification instead of the foreground service. Queue it from the foreground. Persisted with the transfer.
    public bool UserInitiated { get; set; }

    // Returns the resolved HttpMethod based on Type and HttpMethod property
    public HttpMethod GetHttpMethod();
}
```

### HttpTransfer

Represents a queued or active transfer with its current state.

```csharp
public record HttpTransfer(
    HttpTransferRequest Request,
    long? BytesToTransfer,
    long BytesTransferred,
    HttpTransferState Status,
    DateTimeOffset CreatedAt
) : IRepositoryEntity
{
    public string Identifier => this.Request.Identifier;

    // tus only - the upload URL the server returned on creation; persisted so a resume continues the same upload
    public string? TusUploadUri { get; init; }
}
```

### HttpTransferResult

Emitted by the `UpdateReceived` event and returned by `WatchTransfer()` to report transfer progress.

```csharp
public record HttpTransferResult(
    HttpTransferRequest Request,
    HttpTransferState Status,
    TransferProgress Progress,
    Exception? Exception
)
{
    // True if total bytes to transfer is known
    public bool IsDeterministic => this.Progress.IsDeterministic;
}
```

### TransferProgress

Progress metrics for a transfer.

```csharp
public record TransferProgress(
    long BytesPerSecond,        // Current transfer speed
    long? BytesToTransfer,      // Total bytes (null if indeterminate)
    long BytesTransferred       // Bytes transferred so far
)
{
    public static TransferProgress Empty { get; }

    // True if total bytes to transfer is known
    public bool IsDeterministic => this.BytesToTransfer is > 0; // a 0 or unknown (-1) total is not

    // Percentage complete (0.0 to 1.0), or -1 if indeterminate
    public double PercentComplete { get; }

    // Estimated time remaining, or TimeSpan.Zero if indeterminate
    public TimeSpan EstimatedTimeRemaining { get; }
}
```

### TransferHttpContent

Describes body content to send with upload requests.

```csharp
public record TransferHttpContent(
    string Content,                          // The string content
    string ContentType = "text/plain",       // MIME content type
    string Encoding = "utf-8"                // Character encoding (web name)
)
{
    // Form data field name for the content in multipart uploads
    public string? ContentFormDataName { get; set; }

    // Create from an object as JSON using source-generated metadata - trim/AOT safe
    public static TransferHttpContent FromJson<T>(
        T obj,
        JsonTypeInfo<T> jsonTypeInfo
    );

    // Create from an object as JSON by reflection - [RequiresUnreferencedCode]/[RequiresDynamicCode]
    public static TransferHttpContent FromJson(
        object obj,
        JsonSerializerOptions? jsonOptions = null
    );

    // Create from key-value tuples as application/x-www-form-urlencoded
    public static TransferHttpContent FromFormData(
        params (string Key, string Value)[] formValues
    );

    // Create from a dictionary as application/x-www-form-urlencoded
    public static TransferHttpContent FromFormData(
        IDictionary<string, string> dictionary
    );
}
```

### AppleHttpTransferRequest (iOS only)

Extends `HttpTransferRequest` with Apple-specific network configuration options.

```csharp
// Platform: iOS only
public record AppleHttpTransferRequest(
    string Identifier,
    string Uri,
    TransferType Type,
    string LocalFilePath,
    bool UseMeteredConnection = true,
    TransferHttpContent? BodyContent = null,
    IDictionary<string, string>? Headers = null,
    bool AllowsConstrainedNetworkAccess = true,  // Allow low-data mode connections
    bool AllowsCellularAccess = true,             // Allow cellular connections
    bool? AssumesHttp3Capable = null              // Hint that server supports HTTP/3 (iOS 14.5+)
) : HttpTransferRequest(
    Identifier, Uri, Type, LocalFilePath,
    UseMeteredConnection, BodyContent, Headers
);
```

---

## Abstract Base Class

### HttpTransferDelegate

Abstract base class implementing `IHttpTransferDelegate` with built-in error retry and 401 authorization retry logic. On Android, also implements `IAndroidForegroundServiceDelegate`.

```csharp
public abstract partial class HttpTransferDelegate(
    ILogger logger,
    IHttpTransferManager manager,
    int maxErrorRetries = 0
) : IHttpTransferDelegate
{
    protected ILogger Logger { get; }
    protected IHttpTransferManager TransferManager { get; }

    // Maximum number of error retry attempts (set via constructor or property)
    public int MaxErrorRetryAttempts { get; set; }

    // Called on HTTP 401 -- return a new request with refreshed auth headers, or null to cancel
    protected virtual Task<HttpTransferRequest?> OnAuthorizationFailed(
        HttpTransferRequest request, int retries
    );

    // Called before an error retry -- mutate the request or return null to cancel
    protected virtual Task<HttpTransferRequest?> OnBeforeRetry(
        HttpTransferRequest request, int retries
    );

    // Handles error routing (auth vs general errors) with automatic retry
    public Task OnError(HttpTransferRequest request, int statusCode, Exception ex);

    // Override to handle successful completion (default: no-op)
    public virtual Task OnCompleted(HttpTransferRequest request);
}

// Android partial:
// public abstract partial class HttpTransferDelegate : IAndroidForegroundServiceDelegate
// {
//     public abstract void Configure(AndroidX.Core.App.NotificationCompat.Builder builder);
// }
```

---

## UI Monitoring

### HttpTransferMonitor

A service for monitoring transfers in the UI with observable collection support. Registered automatically by `AddHttpTransfers<T>()`.

```csharp
public class HttpTransferMonitor(
    IHttpTransferManager manager,
    IRepository repository,
    ILogger<HttpTransferMonitor> logger
) : IDisposable
{
    // Observable collection of transfer view objects
    public INotifyReadOnlyCollection<HttpTransferObject> Transfers { get; }

    // Whether the monitor is currently active
    public bool IsStarted { get; }

    // Start monitoring transfers. Pass a SynchronizationContext for UI thread marshalling.
    public Task Start(
        bool removeFinished = true,
        bool removeErrors = true,
        bool removeCancelled = true,
        SynchronizationContext? syncContext = null
    );

    // Remove items from the Transfers collection by state
    public void Clear(bool removeFinished, bool removeCancelled, bool removeErrors);

    // Stop monitoring
    public void Stop();

    // Calls Stop()
    public void Dispose();
}
```

### HttpTransferObject

A bindable view object representing a single transfer. Implements `INotifyPropertyChanged`.

```csharp
public class HttpTransferObject : NotifyPropertyChanged
{
    public HttpTransferRequest Request { get; }
    public string Identifier { get; }
    public string Uri { get; }
    public TransferType Type { get; }

    // All properties below raise PropertyChanged
    public double PercentComplete { get; }           // 0.0 to 1.0, or -1 if indeterminate
    public long BytesPerSecond { get; }
    public bool IsDeterministic { get; }
    public long? BytesToTransfer { get; }
    public long BytesTransferred { get; }
    public TimeSpan EstimatedTimeRemaining { get; }
    public HttpTransferState Status { get; }
}
```

---

## Azure Blob Storage Helper

### AzureBlobStorageUploadRequest

Fluent builder for constructing `HttpTransferRequest` objects targeting Azure Blob Storage.

```csharp
public class AzureBlobStorageUploadRequest(string localFilePath)
{
    public string LocalFilePath { get; }
    public string? Identifier { get; set; }
    public string? Uri { get; set; }
    public bool UseMeteredConnection { get; set; }
    public string? SharedAuthorizationKey { get; set; }
    public DateTimeOffset? AuthVersion { get; set; }
    public DateTimeOffset? AuthDate { get; set; }
    public string? SasToken { get; set; }
    public Dictionary<string, string> Headers { get; }

    // Set URI to https://{tenant}.blob.core.windows.net/{containerName}
    public AzureBlobStorageUploadRequest WithBlobContainer(string tenant, string containerName);

    // Set a custom URI
    public AzureBlobStorageUploadRequest WithCustomUri(string uri);

    // Allow metered connections
    public AzureBlobStorageUploadRequest WithMeteredConnection();

    // Add a custom header
    public AzureBlobStorageUploadRequest WithHeader(string key, string value);

    // Authenticate via SAS token (appended as query string)
    public AzureBlobStorageUploadRequest WithSasToken(string sasToken);

    // Authenticate via shared key authorization header
    public AzureBlobStorageUploadRequest WithSharedKeyAuthorization(
        string sharedKey,
        DateTimeOffset? Version = null,
        DateTimeOffset? AuthDate = null
    );

    // Build the final HttpTransferRequest (uses PUT, UploadRaw, sets x-ms-blob-type header)
    public HttpTransferRequest Build();
}
```

---

## AWS S3 Storage Helper

### AwsS3UploadRequest

Fluent builder for constructing `HttpTransferRequest` objects targeting AWS S3. Uses AWS Signature V4 signing with `UNSIGNED-PAYLOAD` — no AWS SDK required.

```csharp
public class AwsS3UploadRequest(string localFilePath)
{
    public string LocalFilePath { get; }
    public string? Identifier { get; set; }
    public bool UseMeteredConnection { get; set; }
    public Dictionary<string, string> Headers { get; }

    public string? BucketName { get; set; }
    public string? Region { get; set; }
    public string? ObjectKey { get; set; }
    public string? CustomUri { get; set; }
    public string? PresignedUrl { get; set; }
    public string? AccessKeyId { get; set; }
    public string? SecretAccessKey { get; set; }
    public string? SessionToken { get; set; }
    public string? ContentType { get; set; }
    public string? StorageClass { get; set; }

    // Set bucket and region — URI becomes https://{bucket}.s3.{region}.amazonaws.com/{key}
    public AwsS3UploadRequest WithBucket(string bucketName, string region);

    // Set the S3 object key (defaults to local filename)
    public AwsS3UploadRequest WithObjectKey(string objectKey);

    // Use a custom endpoint URL (e.g. S3-compatible services like MinIO)
    public AwsS3UploadRequest WithCustomUri(string uri);

    // Authenticate via presigned URL (no signing needed)
    public AwsS3UploadRequest WithPresignedUrl(string presignedUrl);

    // Authenticate via IAM credentials with AWS Signature V4
    public AwsS3UploadRequest WithCredentials(
        string accessKeyId,
        string secretAccessKey,
        string? sessionToken = null
    );

    // Allow metered connections
    public AwsS3UploadRequest WithMeteredConnection();

    // Add a custom header
    public AwsS3UploadRequest WithHeader(string key, string value);

    // Set the Content-Type header (defaults to application/octet-stream)
    public AwsS3UploadRequest WithContentType(string contentType);

    // Set the x-amz-storage-class header (e.g. STANDARD_IA, GLACIER)
    public AwsS3UploadRequest WithStorageClass(string storageClass);

    // Build the final HttpTransferRequest (uses PUT, UploadRaw, sets AWS auth headers)
    public HttpTransferRequest Build();
}
```

---

## tus Resumable Upload Helper

### TusUploadRequest

Fluent builder for a resumable upload to any tus 1.0.0 server with the creation extension (tusd, tusdotnet,
Cloudflare Stream, Vimeo, Supabase). Produces an `HttpTransferRequest` of type `TransferType.UploadTus`.

```csharp
public class TusUploadRequest(string localFilePath)
{
    public string LocalFilePath { get; }
    public string? Identifier { get; set; }
    public string? Endpoint { get; set; }
    public bool UseMeteredConnection { get; set; }
    public long? ChunkSize { get; set; }
    public bool IncludeFileName { get; set; } = true;      // sends "filename" metadata
    public Dictionary<string, string> Metadata { get; }
    public Dictionary<string, string> Headers { get; }       // sent on every tus request

    public TusUploadRequest WithEndpoint(string endpoint);  // required - the creation endpoint
    public TusUploadRequest WithMetadata(string key, string value); // keys: no spaces/commas
    public TusUploadRequest WithChunkSize(long bytes);
    public TusUploadRequest WithoutFileName();
    public TusUploadRequest WithMeteredConnection();
    public TusUploadRequest WithHeader(string key, string value);
    public TusUploadRequest WithBearerToken(string token);

    public HttpTransferRequest Build();                     // throws if endpoint invalid or file missing
}
```

Behaviour: POST creates the upload (Location saved to `HttpTransfer.TusUploadUri`), PATCH sends the file,
and after a pause/network drop/restart a HEAD reads `Upload-Offset` and sending continues from there. Network
drops set `PausedByNoNetwork` (not an error); HTTP 4xx/5xx fail via `OnError`; an expired upload (404/410/403)
is recreated. Blazor WASM throws `NotSupportedException`.

---

## Extension Methods

### HttpTransferExtensions

```csharp
public static class HttpTransferExtensions
{
    // Validates an HttpTransferRequest: checks Identifier is set, file exists for uploads
    // Throws InvalidOperationException or ArgumentException on failure
    public static void AssertValid(this HttpTransferRequest request);

    // Returns true if the TransferType is an upload (UploadMultipart, UploadRaw or UploadTus)
    public static bool IsUpload(this TransferType type);

    // Awaits a specific transfer by identifier to completion and returns the final result.
    // Completes when the transfer reaches Completed or Canceled; throws if the transfer fails.
    // Subscribes to UpdateReceived internally and unsubscribes when it resolves.
    public static Task<HttpTransferResult> WatchTransfer(
        this IHttpTransferManager manager,
        string identifier,
        CancellationToken cancellationToken = default
    );
}
```

### HttpClientExtensions

Foreground-only transfer helpers on `HttpClient` that return `Task` and report real-time progress through an optional `Action<TransferProgress>` callback. These do NOT use the background transfer system.

```csharp
public static class HttpClientExtensions
{
    // Upload a file with progress reporting
    public static Task Upload(
        this HttpClient httpClient,
        string uri,
        string filePath,
        bool sendAsMultipart,
        HttpMethod? httpMethod = null,
        HttpContent? bodyContent = null,
        string contenFormDataName = "value",
        string fileFormDataName = "file",
        (string Name, string Value)[]? headers = null,
        Action<TransferProgress>? onProgress = null,
        CancellationToken cancellationToken = default
    );

    // Download a file with progress reporting
    public static Task Download(
        this HttpClient httpClient,
        string uri,
        string toFilePath,
        int bufferSize = 8192,
        HttpMethod? httpMethod = null,
        HttpContent? bodyContent = null,
        (string Name, string Value)[]? headers = null,
        Action<TransferProgress>? onProgress = null,
        CancellationToken cancellationToken = default
    );
}
```

---

## Usage Examples

### Queue a Download

```csharp
public class MyViewModel
{
    readonly IHttpTransferManager transferManager;

    public MyViewModel(IHttpTransferManager transferManager)
    {
        this.transferManager = transferManager;
    }

    public async Task DownloadFile()
    {
        var request = new HttpTransferRequest(
            Identifier: "download-report-123",
            Uri: "https://example.com/files/report.pdf",
            Type: TransferType.Download,
            LocalFilePath: Path.Combine(
                FileSystem.AppDataDirectory, "report.pdf"
            ),
            UseMeteredConnection: false
        );

        request.AssertValid();
        var transfer = await this.transferManager.Queue(request);
    }
}
```

### Queue a Multipart Upload with JSON Body

```csharp
var content = TransferHttpContent.FromJson(new UploadMetadata(42, "documents"), AppJsonContext.Default.UploadMetadata);

var request = new HttpTransferRequest(
    Identifier: "upload-doc-456",
    Uri: "https://api.example.com/upload",
    Type: TransferType.UploadMultipart,
    LocalFilePath: "/path/to/document.pdf",
    HttpContent: content,
    Headers: new Dictionary<string, string>
    {
        ["Authorization"] = "Bearer my-token"
    }
);

await transferManager.Queue(request);
```

### Queue a Raw Upload

```csharp
var request = new HttpTransferRequest(
    Identifier: "raw-upload-789",
    Uri: "https://api.example.com/files",
    Type: TransferType.UploadRaw,
    LocalFilePath: "/path/to/data.bin"
)
{
    HttpMethod = "PUT"
};

await transferManager.Queue(request);
```

### Watch a Single Transfer

`WatchTransfer` awaits one transfer to completion and returns its final `HttpTransferResult`
(or throws if the transfer fails).

```csharp
try
{
    var result = await transferManager.WatchTransfer("download-report-123");

    Console.WriteLine($"Progress: {result.Progress.PercentComplete:P0}");
    Console.WriteLine($"Speed: {result.Progress.BytesPerSecond} B/s");
    Console.WriteLine("Transfer completed!");
}
catch (Exception ex)
{
    Console.WriteLine($"Transfer failed: {ex.Message}");
}
```

### Watch All Transfers Globally

Subscribe to the `UpdateReceived` and `CountChanged` C# events for a global stream of transfer
updates. Remember to unsubscribe with `-=` when you are done (e.g. in `Dispose`).

```csharp
public class TransferProgressListener : IDisposable
{
    readonly IHttpTransferManager transferManager;

    public TransferProgressListener(IHttpTransferManager transferManager)
    {
        this.transferManager = transferManager;
        this.transferManager.UpdateReceived += this.OnUpdateReceived;
        this.transferManager.CountChanged += this.OnCountChanged;
    }

    void OnUpdateReceived(object? sender, HttpTransferResult result)
        => Console.WriteLine($"{result.Request.Identifier}: {result.Progress.PercentComplete:P0}");

    void OnCountChanged(object? sender, int count)
        => Console.WriteLine($"Active transfers: {count}");

    public void Dispose()
    {
        this.transferManager.UpdateReceived -= this.OnUpdateReceived;
        this.transferManager.CountChanged -= this.OnCountChanged;
    }
}
```

### Monitor All Transfers in the UI

```csharp
public class TransferListViewModel : IDisposable
{
    readonly HttpTransferMonitor monitor;

    public TransferListViewModel(HttpTransferMonitor monitor)
    {
        this.monitor = monitor;
    }

    public INotifyReadOnlyCollection<HttpTransferObject> Transfers
        => this.monitor.Transfers;

    public async Task OnAppearing()
    {
        // Pass SynchronizationContext.Current for UI thread marshalling of collection updates
        await this.monitor.Start(
            removeFinished: true,
            removeErrors: false,
            removeCancelled: true,
            syncContext: SynchronizationContext.Current
        );
    }

    public void Dispose() => this.monitor.Dispose();
}
```

### Upload to Azure Blob Storage

```csharp
var request = new AzureBlobStorageUploadRequest("/path/to/file.zip")
    .WithBlobContainer("myaccount", "my-container")
    .WithSasToken("sv=2021-06-08&ss=b&srt=o&sp=w&se=...")
    .Build();

await transferManager.Queue(request);
```

### Upload to Azure Blob Storage with Shared Key

```csharp
var request = new AzureBlobStorageUploadRequest("/path/to/file.zip")
    .WithBlobContainer("myaccount", "my-container")
    .WithSharedKeyAuthorization("mySharedKey")
    .Build();

await transferManager.Queue(request);
```

### Upload to AWS S3 with Presigned URL

```csharp
var request = new AwsS3UploadRequest("/path/to/file.zip")
    .WithPresignedUrl("https://my-bucket.s3.us-east-1.amazonaws.com/file.zip?X-Amz-Algorithm=...")
    .Build();

await transferManager.Queue(request);
```

### Upload to AWS S3 with IAM Credentials

```csharp
var request = new AwsS3UploadRequest("/path/to/file.zip")
    .WithBucket("my-bucket", "us-east-1")
    .WithObjectKey("uploads/file.zip")
    .WithCredentials(accessKeyId, secretAccessKey, sessionToken)
    .WithContentType("application/zip")
    .WithStorageClass("STANDARD_IA")
    .Build();

await transferManager.Queue(request);
```

### Foreground Download with HttpClient

```csharp
using var httpClient = new HttpClient();

try
{
    await httpClient.Download(
        "https://example.com/largefile.zip",
        "/local/path/largefile.zip",
        bufferSize: 8192,
        onProgress: progress =>
        {
            Console.WriteLine($"{progress.PercentComplete:P0} - {progress.BytesPerSecond} B/s");
        }
    );
    Console.WriteLine("Download complete");
}
catch (Exception ex)
{
    Console.WriteLine($"Error: {ex.Message}");
}
```

### Foreground Upload with HttpClient

```csharp
using var httpClient = new HttpClient();

try
{
    await httpClient.Upload(
        "https://api.example.com/upload",
        "/local/path/photo.jpg",
        sendAsMultipart: true,
        fileFormDataName: "file",
        headers: new[] { ("Authorization", "Bearer token123") },
        onProgress: progress =>
        {
            Console.WriteLine($"{progress.PercentComplete:P0}");
        }
    );
    Console.WriteLine("Upload complete");
}
catch (Exception ex)
{
    Console.WriteLine($"Error: {ex.Message}");
}
```

### Apple-Specific Request Configuration

```csharp
#if IOS
var request = new AppleHttpTransferRequest(
    Identifier: "ios-download-001",
    Uri: "https://example.com/large-file.zip",
    Type: TransferType.Download,
    LocalFilePath: Path.Combine(FileSystem.AppDataDirectory, "large-file.zip"),
    AllowsConstrainedNetworkAccess: false,
    AllowsCellularAccess: false,
    AssumesHttp3Capable: true
);

await transferManager.Queue(request);
#endif
```

### Implementing INativeConfigurator (iOS)

```csharp
#if IOS
using Foundation;
using Shiny.Net.Http;

public class MyNativeConfigurator : INativeConfigurator
{
    public void Configure(NSUrlSessionConfiguration configuration)
    {
        configuration.TimeoutIntervalForResource = 3600; // 1 hour
        configuration.HttpMaximumConnectionsPerHost = 2;
    }

    public void Configure(NSMutableUrlRequest nativeRequest, HttpTransferRequest request)
    {
        nativeRequest.TimeoutInterval = 120;
    }
}
#endif
```

### Delegate with Auth Retry

```csharp
public class AuthRetryDelegate : HttpTransferDelegate
{
    readonly IAuthService authService;

    public AuthRetryDelegate(
        ILogger<AuthRetryDelegate> logger,
        IHttpTransferManager manager,
        IAuthService authService
    ) : base(logger, manager, maxErrorRetries: 3)
    {
        this.authService = authService;
    }

    protected override async Task<HttpTransferRequest?> OnAuthorizationFailed(
        HttpTransferRequest request, int retries)
    {
        if (retries >= 2)
            return null; // Give up after 2 auth retries

        var newToken = await this.authService.RefreshTokenAsync();
        var headers = new Dictionary<string, string>(request.Headers ?? new Dictionary<string, string>())
        {
            ["Authorization"] = $"Bearer {newToken}"
        };

        return request with { Headers = headers };
    }

    public override Task OnCompleted(HttpTransferRequest request)
    {
        this.Logger.LogInformation("Transfer {Id} completed successfully", request.Identifier);
        return Task.CompletedTask;
    }
}
```

---

## Troubleshooting

| Symptom | Cause | Fix |
|---------|-------|-----|
| `InvalidOperationException: Identifier is not set` | `HttpTransferRequest.Identifier` is empty or null | Provide a non-empty unique identifier |
| `ArgumentException: ... does not exist` | Upload file path does not exist on disk | Ensure the file exists before calling `Queue()` |
| Transfer pauses on cellular | `UseMeteredConnection` is `false` | Set `UseMeteredConnection = true` or wait for Wi-Fi |
| No progress events received | Not subscribed to the `UpdateReceived` event or not awaiting `WatchTransfer()` | Attach a handler to `UpdateReceived` (and keep it attached) or `await WatchTransfer(id)` |
| `InvalidOperationException: Already running monitor` | `HttpTransferMonitor.Start()` called twice | Call `Stop()` before calling `Start()` again |
| Transfer stuck in `Pending` on Android | No internet or foreground service not configured | Ensure the delegate implements `IAndroidForegroundServiceDelegate` and internet is available |
| 401 errors not retrying | Using `IHttpTransferDelegate` directly instead of `HttpTransferDelegate` base class | Use `HttpTransferDelegate` and override `OnAuthorizationFailed` |
| `UserInitiated` transfer shows no system progress UI (iOS 26) | `<bundle id>.userjob.*` missing from `BGTaskSchedulerPermittedIdentifiers` (or only the refused 7.4.0 `com.shiny.userjob.*`), or queued from the background | Add the identifier; queue from a UI action. It still runs as a regular background transfer (Live Activity if `AddTransferProgress()` is on) |
| `UserInitiated` transfer uses the foreground service on Android | Android 13 or lower, or queued while the app was not visible | Expected - user-initiated jobs need Android 14+ and a visible app; the transfer runs the regular way |
| iOS transfers not resuming after app kill | Not using `NSUrlSession` background configuration properly | Ensure `INativeConfigurator` is registered if custom session config is needed |
