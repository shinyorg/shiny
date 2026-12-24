using System.Text.Json;
using Xunit;

namespace Shiny.Push.Tests;


public class BrowserPushDataTests
{
    [Fact]
    public void ToData_KeepsStringsAndWritesOtherValuesAsJson()
    {
        using var doc = JsonDocument.Parse("""{"orderId":"42","count":3,"urgent":true,"meta":{"a":1},"tags":["x"],"gone":null}""");
        var data = BrowserPushManager.ToData(doc.RootElement);

        Assert.Equal("42", data["orderId"]);
        Assert.Equal("3", data["count"]);
        Assert.Equal("true", data["urgent"]);
        Assert.Equal("""{"a":1}""", data["meta"]);
        Assert.Equal("""["x"]""", data["tags"]);
        Assert.False(data.ContainsKey("gone"));
    }


    [Fact]
    public void ToData_NonObjectIsEmpty()
    {
        using var doc = JsonDocument.Parse("null");
        Assert.Empty(BrowserPushManager.ToData(doc.RootElement));
        Assert.Empty(BrowserPushManager.ToData(default));
    }
}
