using System.Net;
using System.Text.Json.Nodes;
using Shiny.Locations.Infrastructure;

namespace Shiny.Locations.Push.Tests;


public class ResponderTests : IDisposable
{
    readonly string dir = Directory.CreateTempSubdirectory("shinylp-responder").FullName;
    public void Dispose() => Directory.Delete(this.dir, true);

    static readonly LocationQuery Query = new("q-77", new Uri("https://api.example.com/r/q-77?sig=s%2B"), new Dictionary<string, string> { ["requester"] = "bob" });
    static readonly LocationPushConfig Config = new() { Timeout = TimeSpan.FromMilliseconds(300) };

    sealed class Delegate(Func<LocationQuery, Task<bool>> onQuery) : LocationPushDelegate
    {
        public int Queries { get; private set; }
        public override Task<bool> OnQuery(LocationQuery query)
        {
            this.Queries++;
            return onQuery(query);
        }
    }


    async Task<(LocationQueryRecord Record, CapturingHandler Http, bool FixAsked)> Respond(
        bool registered = true,
        bool permitted = true,
        Func<CancellationToken, Task<LocationFix?>>? getFix = null,
        HttpStatusCode status = HttpStatusCode.OK,
        IEnumerable<ILocationPushDelegate>? delegates = null,
        IReadOnlyDictionary<string, string>? headers = null
    )
    {
        var http = new CapturingHandler(status);
        var store = new LocationQueryStore(this.dir, 50);
        var asked = false;
        var record = await Responders.Create(Config, store, http).Respond(
            Query,
            registered,
            delegates ?? [],
            () => permitted,
            ct =>
            {
                asked = true;
                return getFix?.Invoke(ct) ?? Task.FromResult<LocationFix?>(Fixes.Full);
            },
            headers
        );
        return (record, http, asked);
    }


    static JsonObject Sent(CapturingHandler http) => JsonNode.Parse(Assert.Single(http.Requests).Body)!.AsObject();


    [Fact]
    public async Task AnswersWithTheFix()
    {
        var (record, http, _) = await this.Respond(headers: new Dictionary<string, string> { ["X-Api-Key"] = "k" });

        Assert.Equal(LocationQueryOutcome.Ok, record.Outcome);
        Assert.True(record.Delivered);
        Assert.Equal(Fixes.Full, record.Fix);

        var (request, _) = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://api.example.com/r/q-77?sig=s%2B", request.RequestUri!.OriginalString);
        Assert.Equal("k", request.Headers.GetValues("X-Api-Key").Single());

        var body = Sent(http);
        Assert.Equal("q-77", body["queryId"]!.GetValue<string>());
        Assert.Equal("ok", body["outcome"]!.GetValue<string>());
        Assert.Equal(43.6532, body["latitude"]!.GetValue<double>());
        Assert.Equal("android", body["platform"]!.GetValue<string>());
    }


    [Fact]
    public async Task UnregisteredIsDeniedWithoutAskingAnyone()
    {
        var d = new Delegate(_ => Task.FromResult(true));
        var (record, http, asked) = await this.Respond(registered: false, delegates: [d]);

        Assert.Equal(LocationQueryOutcome.Denied, record.Outcome);
        Assert.False(asked);
        Assert.Equal(0, d.Queries);
        Assert.Equal("denied", Sent(http)["outcome"]!.GetValue<string>());
    }


    [Fact]
    public async Task ADelegateCanRefuse()
    {
        var (record, http, asked) = await this.Respond(delegates: [new Delegate(_ => Task.FromResult(true)), new Delegate(_ => Task.FromResult(false))]);

        Assert.Equal(LocationQueryOutcome.Denied, record.Outcome);
        Assert.False(asked);
        Assert.Null(Sent(http)["latitude"]);
    }


    [Fact]
    public async Task ABrokenDelegateDoesNotSilenceTheDevice()
    {
        var (record, _, _) = await this.Respond(delegates: [new Delegate(_ => throw new InvalidOperationException("boom"))]);
        Assert.Equal(LocationQueryOutcome.Ok, record.Outcome);
    }


    [Fact]
    public async Task MissingPermissionIsDenied()
    {
        var (record, _, asked) = await this.Respond(permitted: false);
        Assert.Equal(LocationQueryOutcome.Denied, record.Outcome);
        Assert.False(asked);
    }


    [Fact]
    public async Task NoFixIsUnavailable()
    {
        var (record, http, _) = await this.Respond(getFix: _ => Task.FromResult<LocationFix?>(null));
        Assert.Equal(LocationQueryOutcome.Unavailable, record.Outcome);
        Assert.Equal("unavailable", Sent(http)["outcome"]!.GetValue<string>());
    }


    [Fact]
    public async Task AFailingFixIsUnavailable()
    {
        var (record, _, _) = await this.Respond(getFix: _ => throw new InvalidOperationException("no provider"));
        Assert.Equal(LocationQueryOutcome.Unavailable, record.Outcome);
    }


    [Fact]
    public async Task ACancelledFixIsATimeout()
    {
        var (record, http, _) = await this.Respond(getFix: async ct =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return null;
        });
        Assert.Equal(LocationQueryOutcome.Timeout, record.Outcome);
        Assert.Equal("timeout", Sent(http)["outcome"]!.GetValue<string>());
    }


    [Fact]
    public async Task AFixThatIgnoresCancellationStillTimesOut()
    {
        var (record, _, _) = await this.Respond(getFix: async _ =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5));
            return Fixes.Full;
        });
        Assert.Equal(LocationQueryOutcome.Timeout, record.Outcome);
    }


    [Fact]
    public async Task AFailedReplyIsRecordedUndelivered()
    {
        var (record, _, _) = await this.Respond(status: HttpStatusCode.Gone);
        Assert.False(record.Delivered);
        Assert.Equal(LocationQueryOutcome.Ok, record.Outcome);
    }


    [Fact]
    public async Task EveryAnswerIsQueued()
    {
        await this.Respond();
        var drained = new LocationQueryStore(this.dir, 50).Drain(LocationPushPlatform.Android);
        var record = Assert.Single(drained);
        Assert.Equal("q-77", record.Query.QueryId);
        Assert.Equal("bob", record.Query.Data["requester"]);
        Assert.Equal(Fixes.Full.ToGpsReading().Position, record.Reading!.Position);
    }
}
