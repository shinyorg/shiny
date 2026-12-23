using System.Text;
using Shiny.Locations.Infrastructure;

namespace Shiny.Locations.Push.Tests;


public class ReplyTests
{
    static string Body(string queryId, LocationQueryOutcome outcome, LocationFix? fix, LocationPushPlatform platform = LocationPushPlatform.Android)
        => Encoding.UTF8.GetString(LocationReplies.Serialize(LocationReplies.Create(queryId, outcome, fix, platform)));


    [Fact]
    public void OkWithEveryValue() => Assert.Equal(
        """{"queryId":"q-1","outcome":"ok","latitude":43.6532,"longitude":-79.3832,"horizontalAccuracy":4.5,"altitude":76.2,"verticalAccuracy":3,"speed":1.25,"course":270.5,"timestamp":"2026-12-23T10:15:30.123Z","platform":"android"}""",
        Body("q-1", LocationQueryOutcome.Ok, Fixes.Full)
    );


    [Fact]
    public void OkWithUnknownValuesWritesNulls() => Assert.Equal(
        """{"queryId":"q-1","outcome":"ok","latitude":51.5072,"longitude":-0.1276,"horizontalAccuracy":35,"altitude":null,"verticalAccuracy":null,"speed":null,"course":null,"timestamp":"2026-12-23T10:15:30.123Z","platform":"ios"}""",
        Body("q-1", LocationQueryOutcome.Ok, Fixes.Partial, LocationPushPlatform.Ios)
    );


    [Theory]
    [InlineData(LocationQueryOutcome.Denied, "denied")]
    [InlineData(LocationQueryOutcome.Timeout, "timeout")]
    [InlineData(LocationQueryOutcome.Unavailable, "unavailable")]
    public void NoFixWritesEveryKeyAsNull(LocationQueryOutcome outcome, string wire) => Assert.Equal(
        $$"""{"queryId":"q-9","outcome":"{{wire}}","latitude":null,"longitude":null,"horizontalAccuracy":null,"altitude":null,"verticalAccuracy":null,"speed":null,"course":null,"timestamp":null,"platform":"android"}""",
        Body("q-9", outcome, null)
    );


    [Fact]
    public void FixIsOnlySentWithOk()
        => Assert.Contains("\"latitude\":null", Body("q", LocationQueryOutcome.Timeout, Fixes.Full));


    [Fact]
    public void OkNeedsAFix()
        => Assert.Throws<ArgumentException>(() => LocationReplies.Create("q", LocationQueryOutcome.Ok, null, LocationPushPlatform.Android));


    [Theory]
    [InlineData(LocationPushPlatform.Ios, "ios")]
    [InlineData(LocationPushPlatform.Android, "android")]
    [InlineData(LocationPushPlatform.Windows, "windows")]
    [InlineData(LocationPushPlatform.MacOS, "macos")]
    [InlineData(LocationPushPlatform.MacCatalyst, "maccatalyst")]
    public void PlatformWireValues(LocationPushPlatform platform, string wire)
        => Assert.Equal(wire, platform.ToWire());


    [Fact]
    public void TimestampIsUtcIsoWithMilliseconds()
    {
        var local = new DateTimeOffset(2026, 12, 23, 5, 15, 30, 123, TimeSpan.FromHours(-5));
        Assert.Equal("2026-12-23T10:15:30.123Z", LocationPushWire.FormatTimestamp(local));
    }


    [Fact]
    public void RequestIsAJsonPostWithStaticHeaders()
    {
        var uri = new Uri("https://api.example.com/r/q?sig=a%2Bb");
        var body = LocationReplies.Create("q", LocationQueryOutcome.Denied, null, LocationPushPlatform.Android);
        using var request = LocationQueryResponder.CreateRequest(uri, body, new Dictionary<string, string> { ["Authorization"] = "Bearer abc", ["X-Device"] = "1" });

        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Same(uri, request.RequestUri);
        Assert.Equal("application/json", request.Content!.Headers.ContentType!.ToString());
        Assert.Equal("Bearer abc", request.Headers.GetValues("Authorization").Single());
        Assert.Equal("1", request.Headers.GetValues("X-Device").Single());
    }


    [Theory]
    [InlineData(false, false, false, LocationQueryOutcome.Denied)]
    [InlineData(false, true, false, LocationQueryOutcome.Denied)]
    [InlineData(true, true, false, LocationQueryOutcome.Ok)]
    [InlineData(true, true, true, LocationQueryOutcome.Ok)]
    [InlineData(true, false, true, LocationQueryOutcome.Timeout)]
    [InlineData(true, false, false, LocationQueryOutcome.Unavailable)]
    public void OutcomeMapping(bool permitted, bool hasFix, bool timedOut, LocationQueryOutcome expected)
        => Assert.Equal(expected, LocationPushWire.Resolve(permitted, hasFix ? Fixes.Partial : null, timedOut));


    [Fact]
    public void ConfigFileCarriesTheSettings()
    {
        var config = new LocationPushConfig
        {
            DesiredAccuracy = LocationQueryAccuracy.HundredMeters,
            Timeout = TimeSpan.FromSeconds(7.5),
            DefaultReplyUri = new Uri("https://fallback.example.com/r")
        };
        var json = LocationReplies.Serialize(LocationReplies.ToConfigFile(config, new Dictionary<string, string> { ["X-Key"] = "v" }));
        Assert.Equal("""{"accuracy":"hundredMeters","timeoutSeconds":7.5,"defaultReplyUri":"https://fallback.example.com/r","headers":{"X-Key":"v"}}""", json);
    }
}
