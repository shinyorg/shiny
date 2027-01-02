using Microsoft.Extensions.Logging.Abstractions;
using Shiny.Infrastructure;

namespace Shiny.TrimTests;


static class CoreScreenTests
{
    public static TrimTest[] All =>
    [
        new("Core screen: metrics are read from the module", ReadMetrics),
        new("Core screen posture: a fold is read from the module", ReadPosture)
    ];


    static async Task ReadMetrics()
    {
        // what wwwroot/screen.js's getScreen returns
        var js = new FakeInProcessJSRuntime()
            .HandleImport()
            .Handle("startListener", (string?)null)
            .Handle("stopListener", (string?)null)
            .Handle("getScreen", """{"width":400,"height":800,"density":2,"orientation":"portrait"}""");

        var screen = new BrowserScreenInfo(js, NullLogger<BrowserScreenInfo>.Instance);
        await screen.StartAsync();

        IScreenInfo info = screen;
        Assert.Equal(800d, info.Metrics.Width, "width in pixels");
        Assert.Equal(DeviceOrientation.Portrait, info.Metrics.Orientation, "orientation");

        await screen.DisposeAsync();
    }


    static async Task ReadPosture()
    {
        // what wwwroot/posture.js's getPosture returns: two side-by-side segments with a 20px hinge
        var js = new FakeInProcessJSRuntime()
            .HandleImport()
            .Handle("startListener", (string?)null)
            .Handle("stopListener", (string?)null)
            .Handle("getPosture", """{"supported":true,"type":"folded","segments":[0,0,500,800,520,0,500,800]}""");

        var posture = new BrowserScreenPosture(js, NullLogger<BrowserScreenPosture>.Instance);
        await posture.StartAsync();

        IScreenPosture current = posture;
        Assert.True(current.IsSupported, "posture supported");
        Assert.Equal(FoldOrientation.Vertical, current.Current.Orientation, "fold orientation");

        await posture.DisposeAsync();
    }
}
