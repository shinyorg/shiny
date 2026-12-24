using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Shiny.ScreenRecorder;

namespace Shiny.TrimTests;


static class ScreenRecorderTests
{
    public static TrimTest[] All =>
    [
        new("ScreenRecorder: start sends its options and stop reads the result", StartAndStop),
        new("ScreenRecorder: a start cancelled while the picker is open aborts the page's capture", CancelledStartAborts)
    ];


    // StartOptions crossing as an object lost its constructor parameter names in trimmed publishes
    // (ConstructorContainsNullParameterNames) - fixed in 4328e0e2, guarded here
    static async Task StartAndStop()
    {
        var js = new FakeJSRuntime()
            .HandleImport()
            .Handle("probe", """{"supported":true,"mimeType":"video/webm","hasMicrophone":true,"hasSystemAudio":false}""")
            .Handle("start", """{"width":1920,"height":1080,"mimeType":"video/webm"}""")
            .Handle("stop", """{"byteSize":1234,"width":1920,"height":1080,"mimeType":"video/webm"}""");

        var recorder = new BlazorScreenRecorder(js, NullLogger<BlazorScreenRecorder>.Instance);
        var request = new ScreenRecordingRequest { FrameRate = 30, IncludeMicrophone = true };

        // as an app does: the probe behind RequestAccess fills Capabilities, which Start checks
        await recorder.RequestAccess(request);
        var recording = await recorder.Start(request);

        // args: [dotNetRef, options]
        using var args = JsonDocument.Parse(js.ArgsOf("start")!);
        var options = args.RootElement[1];
        Assert.Equal(30, options.GetProperty("frameRate").GetInt32(), "frame rate");
        Assert.True(options.GetProperty("includeMicrophone").GetBoolean(), "include microphone");

        var result = await recording.Stop();
        Assert.Equal(1234L, result.ByteSize, "byte size");
        Assert.Equal(1920, result.Width, "width");
    }

    // a cancelled token used to leave the page capturing once the user picked a screen, and every later start
    // failed as "already in progress"
    static async Task CancelledStartAborts()
    {
        // the picker stays up until the caller's token fires, then the user picks a screen
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var aborted = 0;
        var js = new FakeJSRuntime()
            .HandleImport()
            .Handle("probe", """{"supported":true,"mimeType":"video/webm","hasMicrophone":true,"hasSystemAudio":false}""")
            .Handle("start", _ =>
            {
                cts.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
                return """{"width":1920,"height":1080,"mimeType":"video/webm"}""";
            })
            .Handle("abortStart", _ => { Interlocked.Increment(ref aborted); return null; });

        var recorder = new BlazorScreenRecorder(js, NullLogger<BlazorScreenRecorder>.Instance);
        var request = new ScreenRecordingRequest();
        await recorder.RequestAccess(request);

        var cancelled = false;
        try
        {
            await recorder.Start(request, cts.Token);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        Assert.True(cancelled, "the start should be cancelled");
        Assert.Equal(1, Volatile.Read(ref aborted), "abortStart calls");
    }
}
