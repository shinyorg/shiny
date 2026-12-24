using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shiny.Locations;
using Shiny.Locations.Blazor;

namespace Shiny.TrimTests;


static class GpsTests
{
    public static TrimTest[] All =>
    [
        new("GPS: a listener reading arrives", ListenerReading),
        new("GPS: the current reading is read", CurrentReading),
        new("GPS: no current reading is null", NoCurrentReading)
    ];


    // the payload is what wwwroot/gps.js toResult() sends
    const string Position = """{"timestamp":1765411200000,"accuracy":5,"altitude":null,"altitudeAccuracy":null,"heading":90,"latitude":43.65,"longitude":-79.38,"speed":1.5}""";


    // deliberately only StartListener: GetLastReading would keep GeoPosition alive through InvokeAsync<T>
    // and hide a constructor the listener path loses on its own
    static async Task ListenerReading()
    {
        var js = new FakeJSRuntime()
            .HandleImport()
            .Handle("startListener", (string?)null)
            .Handle("stopListener", (string?)null);

        var services = new ServiceCollection().BuildServiceProvider();
        var manager = new GpsManager(js, services, NullLogger<GpsManager>.Instance);

        GpsReading? received = null;
        manager.GpsReadingReceived += (_, r) => received = r;
        await manager.StartListener(new GpsRequest());

        await js.InvokeDotNet(js.DotNetObjectIdPassedTo("startListener"), "OnReading", $"[{Position}]");

        var reading = Assert.NotNull(received, "GPS reading");
        Assert.Equal(43.65, reading.Position.Latitude, "latitude");
        Assert.Equal(90d, reading.Heading, "heading");

        await manager.StopListener();
    }


    // deliberately only GetLastReading, so the listener path doesn't keep anything alive for it
    static async Task CurrentReading()
    {
        var js = new FakeJSRuntime()
            .HandleImport()
            .Handle("getCurrent", Position);

        var services = new ServiceCollection().BuildServiceProvider();
        var manager = new GpsManager(js, services, NullLogger<GpsManager>.Instance);

        var reading = Assert.NotNull(await manager.GetLastReading(), "GPS reading");
        Assert.Equal(-79.38, reading.Position.Longitude, "longitude");
        Assert.Equal(1.5, reading.Speed, "speed");
    }


    // gps.js resolves null when the browser has no geolocation
    static async Task NoCurrentReading()
    {
        var js = new FakeJSRuntime()
            .HandleImport()
            .Handle("getCurrent", "null");

        var services = new ServiceCollection().BuildServiceProvider();
        var manager = new GpsManager(js, services, NullLogger<GpsManager>.Instance);

        Assert.True(await manager.GetLastReading() == null, "no reading");
    }
}
