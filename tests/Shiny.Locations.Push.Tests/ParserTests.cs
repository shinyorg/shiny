using System.Text.Json.Nodes;
using Shiny.Locations.Infrastructure;

namespace Shiny.Locations.Push.Tests;


public class ParserTests
{
    [Theory]
    [MemberData(nameof(Vectors.PayloadNames), MemberType = typeof(Vectors))]
    public void MatchesVector(string name)
    {
        var vector = Vectors.Payload(name);
        var defaultUri = vector.DefaultReplyUri == null ? null : new Uri(vector.DefaultReplyUri);
        var isQuery = LocationQueryParser.TryParse(Vectors.StringValues(vector.Payload), defaultUri, out var query);

        Json.AssertEquivalent(vector.Expected, Describe(isQuery, query));
    }


    [Fact]
    public void DataExcludesQueryKeysAndAps()
    {
        var data = new Dictionary<string, string>
        {
            ["shinyLocationQueryId"] = "q",
            ["shinyLocationQueryReplyUri"] = "https://x.example.com/r",
            ["aps"] = "{}",
            ["a"] = "1",
            ["b"] = "2"
        };
        Assert.True(LocationQueryParser.TryParse(data, null, out var query));
        Assert.Equal(["a", "b"], query!.Data.Keys.Order());
    }


    [Fact]
    public void ReplyUriIsKeptExactly()
    {
        // signed URLs must reach the server byte for byte - percent-escapes included
        const string signed = "https://api.example.com/r/q?exp=1&sig=a%2Bb%2F%3D";
        LocationQueryParser.TryParse(new Dictionary<string, string> { ["shinyLocationQueryId"] = "q", ["shinyLocationQueryReplyUri"] = signed }, null, out var query);
        Assert.Equal(signed, query!.ReplyUri.OriginalString);
        Assert.Equal(signed, query.ReplyUri.AbsoluteUri);
    }


    [Fact]
    public void MarkerIsTheQueryId()
    {
        Assert.True(LocationQueryParser.IsLocationQuery(new Dictionary<string, string> { ["shinyLocationQueryId"] = "" }));
        Assert.False(LocationQueryParser.IsLocationQuery(new Dictionary<string, string> { ["shinyLocationQueryReplyUri"] = "https://x/r" }));
    }


    internal static JsonObject Describe(bool isQuery, LocationQuery? query)
    {
        if (!isQuery)
            return new JsonObject { ["kind"] = "notAQuery" };

        if (query == null)
            return new JsonObject { ["kind"] = "invalid" };

        var data = new JsonObject();
        foreach (var item in query.Data)
            data[item.Key] = item.Value;

        return new JsonObject
        {
            ["kind"] = "query",
            ["queryId"] = query.QueryId,
            ["replyUri"] = query.ReplyUri.OriginalString,
            ["data"] = data
        };
    }
}
