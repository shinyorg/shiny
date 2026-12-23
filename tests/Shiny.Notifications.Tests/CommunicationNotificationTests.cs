using System.Text.Json;
using Xunit;

namespace Shiny.Notifications.Tests;


public class CommunicationNotificationTests
{
    static Notification Message(Action<Notification>? configure = null)
    {
        var n = new Notification
        {
            Message = "hello",
            Sender = new NotificationPerson("u42", "Ada", "https://example.com/ada.png", "ada@example.com", NotificationPersonHandleType.EmailAddress)
        };
        configure?.Invoke(n);
        return n;
    }


    [Fact]
    public void ValidSender_Passes() => Message().AssertValid();


    [Fact]
    public void ConversationFields_WithoutSender_Throw()
    {
        Assert.Throws<InvalidOperationException>(() => new Notification { Message = "x", ConversationId = "c" }.AssertValid());
        Assert.Throws<InvalidOperationException>(() => new Notification { Message = "x", ConversationTitle = "Team" }.AssertValid());
        Assert.Throws<InvalidOperationException>(() => new Notification { Message = "x", Recipients = [new("a", "A")] }.AssertValid());
    }


    [Fact]
    public void SenderWithoutIdOrName_Throws()
    {
        Assert.Throws<InvalidOperationException>(() => Message(x => x.Sender = new("", "Ada")).AssertValid());
        Assert.Throws<InvalidOperationException>(() => Message(x => x.Sender = new("u1", " ")).AssertValid());
        Assert.Throws<InvalidOperationException>(() => Message(x => x.Recipients = [new("u2", "")]).AssertValid());
    }


    [Fact]
    public void ConversationId_DefaultsToSender()
    {
        Assert.Equal("u42", Message().GetConversationId());
        Assert.Equal("c1", Message(x => x.ConversationId = "c1").GetConversationId());
        Assert.Null(new Notification { Message = "x" }.GetConversationId());
    }


    [Fact]
    public void GroupConversation_FromTitleOrRecipients()
    {
        Assert.False(Message().IsGroupConversation());
        Assert.False(Message(x => x.Recipients = [new("b", "Bo")]).IsGroupConversation());
        Assert.True(Message(x => x.Recipients = [new("b", "Bo"), new("c", "Cy")]).IsGroupConversation());
        Assert.True(Message(x => x.ConversationTitle = "Team").IsGroupConversation());
    }


    [Fact]
    public void TryToNative_CopiesConversation()
    {
        var source = Message(x =>
        {
            x.ConversationId = "c1";
            x.ConversationTitle = "Team";
            x.Recipients = [new("b", "Bo")];
        });
        var copy = source.TryToNative<TestNotification>();

        Assert.Same(source.Sender, copy.Sender);
        Assert.Equal("c1", copy.ConversationId);
        Assert.Equal("Team", copy.ConversationTitle);
        Assert.Same(source.Recipients, copy.Recipients);
    }


    [Fact]
    public void SourceGeneratedJson_RoundTripsConversation()
    {
        // Android persists scheduled notifications and carries them through intents as JSON
        var source = Message(x =>
        {
            x.ConversationId = "c1";
            x.ConversationTitle = "Team";
            x.Recipients = [new("b", "Bo", Handle: "+15550100", HandleType: NotificationPersonHandleType.PhoneNumber)];
        });
        var json = JsonSerializer.Serialize(source, ShinyNotificationsJsonContext.Default.Notification);
        var back = JsonSerializer.Deserialize(json, ShinyNotificationsJsonContext.Default.Notification)!;

        Assert.Equal(source.Sender, back.Sender);
        Assert.Equal("c1", back.ConversationId);
        Assert.Equal("Team", back.ConversationTitle);
        Assert.Equal(source.Recipients, back.Recipients);
    }


    public class TestNotification : Notification;
}
