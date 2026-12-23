namespace Shiny.LiveActivities.Tests;


/// <summary>
/// A broadcast channel (iOS 18 <c>pushType: .channel</c>) and a per-activity push token are mutually
/// exclusive in ActivityKit; the request is rejected before it reaches the platform.
/// </summary>
public class RequestValidationTests
{
    static LiveActivityRequest Request(string? channelId, bool requestPushToken) => new()
    {
        Content = new LiveActivityContent { Title = "Score" },
        ChannelId = channelId,
        RequestPushToken = requestPushToken
    };


    [Fact]
    public void NoChannel_WithToken_IsValid()
        => Request(null, true).Validate();


    [Fact]
    public void NoChannel_NoToken_IsValid()
        => Request(null, false).Validate();


    [Fact]
    public void Channel_WithoutToken_IsValid()
        => Request("game-1234", false).Validate();


    [Fact]
    public void Channel_WithToken_Throws()
    {
        var ex = Assert.Throws<ArgumentException>(() => Request("game-1234", true).Validate());
        Assert.Contains("RequestPushToken", ex.Message);
    }


    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void EmptyChannel_Throws(string channelId)
        => Assert.Throws<ArgumentException>(() => Request(channelId, false).Validate());


    [Fact]
    public void ChannelId_DefaultsToNull()
        => Assert.Null(new LiveActivityRequest { Content = new LiveActivityContent() }.ChannelId);
}
