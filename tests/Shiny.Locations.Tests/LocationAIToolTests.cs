using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Shiny.Locations.Extensions.AI;
using Xunit;

namespace Shiny.Locations.Tests;


public class LocationAIToolTests
{
    static readonly Position London = new(51.5074, -0.1278);
    static readonly Position NewYork = new(40.7128, -74.0060);


    static AIFunction Tool(string name, Position here)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IGpsManager>(new FixedGpsManager(here));
        services.AddLocationAITool();
        var tools = services.BuildServiceProvider().GetRequiredService<LocationAITools>().Tools;
        return (AIFunction)tools.First(x => ((AIFunction)x).Name == name);
    }


    static async Task<JsonElement> Invoke(AIFunction fn, params (string Key, object? Value)[] args)
    {
        var arguments = new AIFunctionArguments();
        foreach (var (k, v) in args)
            arguments[k] = v;

        var result = await fn.InvokeAsync(arguments, CancellationToken.None);
        return JsonSerializer.SerializeToElement(result);
    }


    [Theory]
    [InlineData("NaN", "0")]
    [InlineData("0", "NaN")]
    [InlineData("Infinity", "0")]
    public async Task DistanceTo_RejectsNonFiniteCoordinates(string lat, string lng)
    {
        var json = await Invoke(Tool("get_distance_to", London), ("latitude", lat), ("longitude", lng));
        Assert.True(json.TryGetProperty("error", out _));
    }


    [Fact]
    public async Task TravelTime_RejectsNonFiniteSpeed()
    {
        var json = await Invoke(Tool("estimate_travel_time", London), ("latitude", 40.0), ("longitude", -74.0), ("speedKmh", "NaN"));
        Assert.True(json.TryGetProperty("error", out _));
    }


    [Fact]
    public async Task DistanceTo_BearingIsTheInitialGreatCircleBearing()
    {
        // London -> New York: the great circle leaves heading ~288 degrees (WNW); the rhumb line would be ~256
        var json = await Invoke(Tool("get_distance_to", London), ("latitude", NewYork.Latitude), ("longitude", NewYork.Longitude));
        var bearing = json.GetProperty("bearingDegrees").GetDouble();
        Assert.InRange(bearing, 287.5, 289.0);
    }


    [Fact]
    public async Task DistanceTo_DueEastAlongTheEquator()
    {
        var json = await Invoke(Tool("get_distance_to", new Position(0, 0)), ("latitude", 0.0), ("longitude", 10.0));
        Assert.Equal(90, json.GetProperty("bearingDegrees").GetDouble(), 1);
    }


    sealed class FixedGpsManager(Position position) : IGpsManager
    {
        public GpsRequest? CurrentListener => null;
        public event EventHandler<GpsReading>? GpsReadingReceived { add { } remove { } }
        public AccessState GetCurrentStatus(GpsRequest request) => AccessState.Available;
        public Task<AccessState> RequestAccess(GpsRequest request) => Task.FromResult(AccessState.Available);
        public Task<GpsReading?> GetLastReading(TimeSpan? timeout = null)
            => Task.FromResult<GpsReading?>(new GpsReading(position, 5, DateTimeOffset.UtcNow, 0, 0, 0, 0, 0));
        public Task StartListener(GpsRequest request) => Task.CompletedTask;
        public Task StopListener() => Task.CompletedTask;
    }
}
