using Xunit;

namespace Shiny.Push.Tests;


public class PushConversationTests
{
    [Fact]
    public void ReadsEveryKey()
    {
        var c = PushConversation.Find(new Dictionary<string, string>
        {
            ["shiny.sender.id"] = "u42",
            ["shiny.sender.name"] = " Ada ",
            ["shiny.sender.image"] = "https://example.com/ada.png",
            ["shiny.sender.handle"] = "ada@example.com",
            ["shiny.conversation.id"] = "c1",
            ["shiny.conversation.title"] = "Team"
        })!;

        Assert.Equal(new PushSender("u42", "Ada", "https://example.com/ada.png", "ada@example.com"), c.Sender);
        Assert.Equal("c1", c.ConversationId);
        Assert.Equal("Team", c.ConversationTitle);
        Assert.True(c.IsGroup);
    }


    [Fact]
    public void RequiresSenderIdAndName()
    {
        Assert.Null(PushConversation.Find(null));
        Assert.Null(PushConversation.Find(new Dictionary<string, string> { ["shiny.sender.id"] = "u1" }));
        Assert.Null(PushConversation.Find(new Dictionary<string, string> { ["shiny.sender.name"] = "Ada" }));
        Assert.Null(PushConversation.Find(new Dictionary<string, string> { ["shiny.sender.id"] = "u1", ["shiny.sender.name"] = " " }));
    }


    [Fact]
    public void Defaults_OneToOneConversationWithTheSender()
    {
        var c = PushConversation.Find(new Dictionary<string, string> { ["shiny.sender.id"] = "u1", ["shiny.sender.name"] = "Bo" })!;
        Assert.Equal("u1", c.ConversationId);
        Assert.Null(c.ConversationTitle);
        Assert.False(c.IsGroup);
    }


    [Fact]
    public void NonWebAvatar_IsIgnored()
    {
        var c = PushConversation.Find(new Dictionary<string, string>
        {
            ["shiny.sender.id"] = "u1",
            ["shiny.sender.name"] = "Bo",
            ["shiny.sender.image"] = "file:///etc/passwd"
        })!;
        Assert.Null(c.Sender.ImageUri);
    }


    [Fact]
    public void PushNotification_ExposesConversation()
    {
        var push = new PushNotification(new Dictionary<string, string> { ["shiny.sender.id"] = "u1", ["shiny.sender.name"] = "Bo" }, null);
        Assert.Equal("Bo", push.Conversation?.Sender.DisplayName);
        Assert.Null(new PushNotification(new Dictionary<string, string>(), null).Conversation);
    }


    [Theory]
    [InlineData("ada@example.com", "mailto:ada@example.com")]
    [InlineData(" +1 (555) 010-2000 ", "tel:+1 (555) 010-2000")]
    [InlineData("ada_l", null)]
    [InlineData("+-", null)]
    [InlineData(null, null)]
    public void HandleUri(string? handle, string? expected)
        => Assert.Equal(expected, PushConversation.GetHandleUri(handle));
}
