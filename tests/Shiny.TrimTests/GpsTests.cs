using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shiny.Locations;
using Shiny.Locations.Blazor;

namespace Shiny.TrimTests;


static class GpsTests
{
    public static TrimTest[] All =>
    [
        new("GPS: a listener reading arrives", ListenerReading)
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
}
