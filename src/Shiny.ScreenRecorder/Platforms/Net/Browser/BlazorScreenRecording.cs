using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

namespace Shiny.ScreenRecorder;


/// <summary>A live <c>MediaRecorder</c> session.</summary>
class BlazorScreenRecording : AbstractScreenRecording
{
    readonly IJSObjectReference module;
    readonly DotNetObjectReference<BlazorScreenRecording> selfRef;

    int width;
    int height;
    string mimeType = "video/webm";


    public BlazorScreenRecording(
        ScreenRecordingRequest request,
        ScreenRecorderCapabilities capabilities,
        string platformReason,
        IJSObjectReference module,
        ILogger logger
    ) : base(request, capabilities, platformReason, logger)
    {
        this.module = module;
        this.selfRef = DotNetObjectReference.Create(this);
    }


    public async Task Start(CancellationToken ct)
    {
        var options = new StartOptions(
            this.Request.FrameRate,
            this.Request.VideoBitrate,
            this.Request.MaxWidth,
            this.Request.IncludeMicrophone,
            this.Request.IncludeSystemAudio
        );

        // IJSRuntime serializes arguments as object, so the trimmer never learns that System.Text.Json
        // reads StartOptions' constructor parameters - a trimmed publish drops their names and the call
        // throws ConstructorContainsNullParameterNames. A source-generated JsonElement goes across as-is
        var json = JsonSerializer.SerializeToElement(options, BlazorScreenRecordingJsonContext.Default.StartOptions);

        StartResult result;
        try
        {
            var started = await this.module.InvokeAsync<JsonElement>("start", ct, this.selfRef, json).ConfigureAwait(false);
            result = started.Deserialize(BlazorScreenRecordingJsonContext.Default.StartResult)
                ?? throw new ScreenRecorderException("The browser did not report the recording it started");
        }
        catch (JSException ex)
        {
            // nothing will ever stop or cancel a session that never started, so the reference is released here
            this.selfRef.Dispose();

            // the browser reports a declined picker as NotAllowedError, which is the same shape as
            // a page that is not a secure context or was not responding to a user gesture
            throw ex.Message.Contains("NotAllowed", StringComparison.OrdinalIgnoreCase)
                ? new ScreenRecorderPermissionException("The browser refused screen capture - the user cancelled the picker, the page is not on HTTPS, or Start was not called from a user gesture", ex)
                : new ScreenRecorderException($"The browser could not start screen capture - {ex.Message}", ex);
        }
        catch (OperationCanceledException)
        {
            // the JS start keeps going after .NET stops waiting - with the picker still up, the user
            // would pick a screen and leave the browser capturing behind a session nobody holds, and
            // every later start would fail as "already in progress"
            await this.AbortStart().ConfigureAwait(false);
            this.selfRef.Dispose();
            throw;
        }
        catch
        {
            this.selfRef.Dispose();
            throw;
        }

        this.width = result.Width;
        this.height = result.Height;
        this.mimeType = result.MimeType;

        this.BeginClock();
    }


    async Task AbortStart()
    {
        try
        {
            await this.module.InvokeVoidAsync("abortStart", CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // best effort - the page or circuit may already be gone, and the cancellation is what the caller hears
            this.Logger.CancelFailed(ex);
        }
    }


    /// <summary>The browser's own "Stop sharing" bar ended the capture.</summary>
    [JSInvokable]
    public void OnTrackEnded() => this.OnPlatformStopped(ScreenRecordingFaultReason.RevokedByUser, null);


    protected override async Task OnPause(CancellationToken ct)
        => await this.module.InvokeVoidAsync("pause", ct).ConfigureAwait(false);


    protected override async Task OnResume(CancellationToken ct)
        => await this.module.InvokeVoidAsync("resume", ct).ConfigureAwait(false);


    protected override async Task<ScreenRecordingResult> OnStop(CancellationToken ct)
    {
        StopResult? result;
        try
        {
            // results are read through BlazorScreenRecordingJsonContext too: typed, they need reflection-based JSON
            var stopped = await this.module.InvokeAsync<JsonElement>("stop", ct).ConfigureAwait(false);
            result = stopped.ValueKind == JsonValueKind.Object
                ? stopped.Deserialize(BlazorScreenRecordingJsonContext.Default.StopResult)
                : null;
        }
        finally
        {
            // the module drops its own handle on stop; without this every recording kept one
            // DotNetObjectReference (and the session behind it) alive for the life of the app
            this.selfRef.Dispose();
        }

        if (result == null)
            throw new ScreenRecorderException("The browser produced no recording");

        return new BlazorScreenRecordingResult(this.module)
        {
            Duration = this.Elapsed,
            ByteSize = result.ByteSize,
            Width = result.Width == 0 ? this.width : result.Width,
            Height = result.Height == 0 ? this.height : result.Height,
            MimeType = String.IsNullOrEmpty(result.MimeType) ? this.mimeType : result.MimeType
        };
    }


    protected override async Task OnCancel(CancellationToken ct)
    {
        try
        {
            await this.module.InvokeVoidAsync("cancel", ct).ConfigureAwait(false);
        }
        catch (JSDisconnectedException)
        {
            // the circuit or page is gone; the browser has already released the stream
        }
        finally
        {
            this.selfRef.Dispose();
        }
    }


    // there is no file, so the base implementation's delete has nothing to do
    protected override void DeleteOutput() { }


    internal record StartOptions(int? FrameRate, int? VideoBitrate, int? MaxWidth, bool IncludeMicrophone, bool IncludeSystemAudio);
    internal record StartResult(int Width, int Height, string MimeType);
    internal record StopResult(long ByteSize, int Width, int Height, string MimeType);
}


// JSInterop's own options: camelCase names, read case-insensitively
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(BlazorScreenRecording.StartOptions))]
[JsonSerializable(typeof(BlazorScreenRecording.StartResult))]
[JsonSerializable(typeof(BlazorScreenRecording.StopResult))]
[JsonSerializable(typeof(BlazorScreenRecorder.BrowserProbe))]
partial class BlazorScreenRecordingJsonContext : JsonSerializerContext;
