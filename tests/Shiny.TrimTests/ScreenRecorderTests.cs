using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Shiny.ScreenRecorder;

namespace Shiny.TrimTests;


static class ScreenRecorderTests
{
    public static TrimTest[] All =>
    [
        new("ScreenRecorder: start sends its options and stop reads the result", StartAndStop)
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
}
