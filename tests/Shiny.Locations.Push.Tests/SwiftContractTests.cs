using System.Text;
using System.Text.Json.Nodes;
using Shiny.Locations.Infrastructure;

namespace Shiny.Locations.Push.Tests;


/// <summary>
/// The iOS extension's Swift (ShinyLocationPushCore.swift) and the C# side must agree on the wire: the same payloads
/// parse to the same query, the same reply body goes to the server, the records Swift queues are what C# reads, and
/// the config C# writes is what Swift reads.
/// </summary>
public class SwiftContractTests(SwiftHarnessFixture swift) : IClassFixture<SwiftHarnessFixture>, IDisposable
{
    readonly string dir = Directory.CreateTempSubdirectory("shinylp-contract").FullName;
    public void Dispose() => Directory.Delete(this.dir, true);

    string WritePayload(JsonObject payload)
    {
        var path = Path.Combine(this.dir, Guid.NewGuid().ToString("N") + ".payload.json");
        File.WriteAllText(path, payload.ToJsonString());
        return path;
    }


    [Theory]
    [MemberData(nameof(Vectors.PayloadNames), MemberType = typeof(Vectors))]
    public void SwiftParsesLikeTheVector(string name)
    {
        if (!OperatingSystem.IsMacOS())
            return;

        var vector = Vectors.Payload(name);
        var args = new List<string> { "parse", this.WritePayload(vector.Payload) };
        if (vector.DefaultReplyUri != null)
            args.Add(vector.DefaultReplyUri);

        Json.AssertEquivalent(vector.Expected, JsonNode.Parse(swift.Invoke(args.ToArray())));
    }


    public static TheoryData<string, string, bool> ReplyCases() => new()
    {
        { "full", "ok", true },
        { "partial", "ok", true },
        { "none", "denied", false },
        { "none", "timeout", false },
        { "none", "unavailable", false },
        { "full", "timeout", true }      // a fix is only ever sent with ok
    };


    [MacFact]
    public void ReplyBodiesMatch()
    {
        foreach (var (fixName, outcomeWire, hasFix) in ReplyCases().Select(x => ((string)x[0], (string)x[1], (bool)x[2])))
        {
            var fix = fixName switch { "full" => Fixes.Full, "partial" => Fixes.Partial, _ => null };
            var outcome = LocationPushWire.ParseOutcome(outcomeWire)!.Value;
            var csharp = Encoding.UTF8.GetString(LocationReplies.Serialize(LocationReplies.Create("q-1", outcome, fix, LocationPushPlatform.Ios)));
            var fixArg = hasFix ? Fixes.WriteFixFile(fix!, this.dir) : "-";
            var swiftJson = swift.Invoke("reply", "q-1", outcomeWire, fixArg, "ios");

            Json.AssertEquivalent(JsonNode.Parse(csharp), JsonNode.Parse(swiftJson), $"{fixName}/{outcomeWire}");
        }
    }


    [MacFact]
    public void ReplyRequestMatches()
    {
        const string uri = "https://api.example.com/location-replies/q?exp=1&sig=abc%2Bdef%3D";
        var headersPath = Path.Combine(this.dir, "headers.json");
        File.WriteAllText(headersPath, """{"Authorization":"Bearer abc"}""");

        var request = JsonNode.Parse(swift.Invoke("request", uri, headersPath, "q"))!.AsObject();
        Assert.Equal("POST", request["method"]!.GetValue<string>());
        Assert.Equal(uri, request["url"]!.GetValue<string>());
        var headers = request["headers"]!.AsObject();
        Assert.Equal("application/json", headers["Content-Type"]!.GetValue<string>());
        Assert.Equal("Bearer abc", headers["Authorization"]!.GetValue<string>());
    }


    [MacFact]
    public void RecordsQueuedBySwiftAreReadByCSharp()
    {
        var payload = this.WritePayload(Vectors.Payload("apns-full").Payload);
        var at = Fixes.Timestamp.AddSeconds(5).ToUnixTimeMilliseconds().ToString();
        swift.Invoke("record", this.dir, payload, "ok", Fixes.WriteFixFile(Fixes.Partial, this.dir), "true", at);
        swift.Invoke("record", this.dir, payload, "denied", "-", "false", at);

        var drained = new LocationQueryStore(this.dir, 50).Drain(LocationPushPlatform.Ios);
        Assert.Equal(2, drained.Count);

        var ok = drained[0];
        Assert.Equal("q-123", ok.Query.QueryId);
        Assert.Equal("https://api.example.com/location-replies/q-123?exp=1767000000&sig=abc%2Bdef%3D", ok.Query.ReplyUri.OriginalString);
        Assert.Equal(new Dictionary<string, string> { ["requester"] = "alice", ["reason"] = "family-check" }, ok.Query.Data);
        Assert.Equal(LocationQueryOutcome.Ok, ok.Outcome);
        Assert.Equal(Fixes.Partial, ok.Fix);
        Assert.Equal(Fixes.Timestamp.AddSeconds(5), ok.At);
        Assert.True(ok.Delivered);

        Assert.Equal(LocationQueryOutcome.Denied, drained[1].Outcome);
        Assert.Null(drained[1].Fix);
        Assert.False(drained[1].Delivered);
    }


    [MacFact]
    public void SwiftAppendAfterATornLineKeepsTheRecord()
    {
        var payload = this.WritePayload(Vectors.Payload("apns-full").Payload);
        var at = Fixes.Timestamp.AddSeconds(5).ToUnixTimeMilliseconds().ToString();
        File.WriteAllText(Path.Combine(this.dir, "queue.jsonl"), "{\"queryId\":\"torn\",\"replyU");
        swift.Invoke("record", this.dir, payload, "denied", "-", "false", at);

        var drained = new LocationQueryStore(this.dir, 50).Drain(LocationPushPlatform.Ios);
        Assert.Equal("q-123", Assert.Single(drained).Query.QueryId);
    }


    [MacFact]
    public void SwiftAppendWaitsWhileTheAppDrains()
    {
        var payload = this.WritePayload(Vectors.Payload("apns-full").Payload);
        var at = Fixes.Timestamp.AddSeconds(5).ToUnixTimeMilliseconds().ToString();
        var store = new LocationQueryStore(this.dir, 50);

        Task<string> append;
        using (store.LockQueue())
        {
            append = Task.Run(() => swift.Invoke("record", this.dir, payload, "denied", "-", "false", at));
            Thread.Sleep(500);
            Assert.False(append.IsCompleted, "the extension appended while the app held the queue lock");
            Assert.False(File.Exists(Path.Combine(this.dir, "queue.jsonl")));
        }

        Assert.True(append.Wait(TimeSpan.FromSeconds(10)));
        Assert.Equal("q-123", Assert.Single(store.Drain(LocationPushPlatform.Ios)).Query.QueryId);
    }


    [MacFact]
    public void SwiftReadsTheConfigCSharpWrites()
    {
        Assert.Equal("null", swift.Invoke("config", this.dir));

        var config = new LocationPushConfig
        {
            DesiredAccuracy = LocationQueryAccuracy.Kilometer,
            Timeout = TimeSpan.FromSeconds(12.5),
            DefaultReplyUri = new Uri("https://fallback.example.com/r?k=a%2Bb")
        };
        var headers = new Dictionary<string, string> { ["Authorization"] = "Bearer x" };
        File.WriteAllText(Path.Combine(this.dir, LocationPushWire.ConfigFileName), LocationReplies.Serialize(LocationReplies.ToConfigFile(config, headers)));

        Json.AssertEquivalent(
            JsonNode.Parse("""{"accuracy":"kilometer","timeoutSeconds":12.5,"defaultReplyUri":"https://fallback.example.com/r?k=a%2Bb","headers":{"Authorization":"Bearer x"}}"""),
            JsonNode.Parse(swift.Invoke("config", this.dir))
        );

        // defaults, and no headers
        File.WriteAllText(Path.Combine(this.dir, LocationPushWire.ConfigFileName), LocationReplies.Serialize(LocationReplies.ToConfigFile(new LocationPushConfig(), null)));
        Json.AssertEquivalent(
            JsonNode.Parse("""{"accuracy":"best","timeoutSeconds":10,"defaultReplyUri":null,"headers":{}}"""),
            JsonNode.Parse(swift.Invoke("config", this.dir))
        );
    }


    [MacFact]
    public void OutcomeMappingMatches()
    {
        foreach (var permitted in new[] { true, false })
        foreach (var hasFix in new[] { true, false })
        foreach (var timedOut in new[] { true, false })
        {
            var expected = LocationPushWire.Resolve(permitted, hasFix ? Fixes.Partial : null, timedOut).ToWire();
            Assert.Equal(expected, swift.Invoke("resolve", permitted.ToString().ToLowerInvariant(), hasFix.ToString().ToLowerInvariant(), timedOut.ToString().ToLowerInvariant()));
        }
    }
}
