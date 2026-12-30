using System.Xml.Linq;
using Xunit;

namespace Shiny.Notifications.Tests;


// The Windows toast XML (Platforms/Windows BuildToastXml), built off the Windows APIs so it is checked here. Every
// test parses the result - a toast with invalid XML is silently not shown.
public class WindowsToastXmlTests
{
    static XElement Build(Notification notification, Channel? channel = null, string? image = null)
        => XDocument.Parse(WindowsToastXml.Build(notification, channel ?? Channel.Default, image)).Root!;


    static Notification Basic() => new() { Id = 1, Title = "Title", Message = "Message" };


    [Fact]
    public void Texts_AreTitleSubtitleMessage_InOrder()
    {
        var n = Basic();
        n.Subtitle = "Subtitle";
        var texts = Build(n).Descendants("text").Select(x => x.Value).ToList();
        Assert.Equal(["Title", "Subtitle", "Message"], texts);
    }


    [Fact]
    public void Texts_SkipEmpty()
    {
        var texts = Build(new Notification { Id = 1, Message = "Only" }).Descendants("text").Select(x => x.Value).ToList();
        Assert.Equal(["Only"], texts);
    }


    [Fact]
    public void Content_IsEscaped()
    {
        var n = new Notification { Id = 1, Title = "<b>Tom & Jerry</b>", Message = "\"quoted\" 'single'" };
        var texts = Build(n).Descendants("text").Select(x => x.Value).ToList();
        Assert.Equal(["<b>Tom & Jerry</b>", "\"quoted\" 'single'"], texts);
    }


    // values are only XML-escaped, so a value holding '&' or '=' can't be told apart from a separator once Windows
    // hands the launch string back - only the unambiguous case is pinned here
    [Fact]
    public void Payload_IsTheLaunchArgument()
    {
        var n = Basic();
        n.Payload = new Dictionary<string, string> { ["a"] = "1", ["b"] = "<two>" };
        Assert.Equal("a=1&b=<two>", Build(n).Attribute("launch")?.Value);
    }


    [Fact]
    public void NoPayload_NoLaunchArgument()
        => Assert.Null(Build(Basic()).Attribute("launch"));


    [Theory]
    [InlineData(ChannelImportance.Critical, "urgent")]
    [InlineData(ChannelImportance.High, "reminder")]
    [InlineData(ChannelImportance.Normal, null)]
    [InlineData(ChannelImportance.Low, null)]
    public void Scenario_FollowsImportance(ChannelImportance importance, string? scenario)
        => Assert.Equal(scenario, Build(Basic(), new Channel { Identifier = "c", Importance = importance }).Attribute("scenario")?.Value);


    [Fact]
    public void Image_IsAHeroFileUri()
    {
        var path = Path.Combine(Path.GetTempPath(), "shiny image.png");
        var image = Assert.Single(Build(Basic(), image: path).Descendants("image"));
        Assert.Equal("hero", image.Attribute("placement")?.Value);
        Assert.Equal(new Uri(path).AbsoluteUri, image.Attribute("src")?.Value);
    }


    [Fact]
    public void NoImage_NoImageElement()
        => Assert.Empty(Build(Basic()).Descendants("image"));


    [Fact]
    public void Actions_TextReply_HasAnInputWithPlaceholder_AndIcons()
    {
        var channel = new Channel
        {
            Identifier = "c",
            Actions =
            [
                ChannelAction.Create("reply", "Reply", ChannelActionType.TextReply),
                ChannelAction.Create("ok", "OK", ChannelActionType.None)
            ]
        };
        channel.Actions[0].TextInputPlaceholder = "Say something";
        channel.Actions[1].Icon = "ms-appx:///Assets/ok.png";

        var actions = Assert.Single(Build(Basic(), channel).Elements("actions"));
        var input = Assert.Single(actions.Elements("input"));
        Assert.Equal("reply", input.Attribute("id")?.Value);
        Assert.Equal("text", input.Attribute("type")?.Value);
        Assert.Equal("Say something", input.Attribute("placeHolderContent")?.Value);

        var buttons = actions.Elements("action").ToList();
        Assert.Equal(2, buttons.Count);
        Assert.Equal("action=reply", buttons[0].Attribute("arguments")?.Value);
        Assert.Equal("reply", buttons[0].Attribute("hint-inputId")?.Value);
        Assert.Equal("action=ok", buttons[1].Attribute("arguments")?.Value);
        Assert.Equal("ms-appx:///Assets/ok.png", buttons[1].Attribute("imageUri")?.Value);
        Assert.Null(buttons[0].Attribute("imageUri"));
    }


    [Fact]
    public void Actions_TextReplyWithoutPlaceholder_UsesTheTitle()
    {
        var channel = new Channel { Identifier = "c", Actions = [ChannelAction.Create("reply", "Reply", ChannelActionType.TextReply)] };
        Assert.Equal("Reply", Build(Basic(), channel).Descendants("input").Single().Attribute("placeHolderContent")?.Value);
    }


    [Fact]
    public void NoActions_NoActionsElement()
        => Assert.Empty(Build(Basic()).Elements("actions"));


    [Fact]
    public void Sound_NotificationWinsOverTheChannel()
    {
        var n = Basic();
        n.Sound = "ms-appx:///Assets/ding.wav";
        var audio = Assert.Single(Build(n, new Channel { Identifier = "c", Sound = ChannelSound.None }).Elements("audio"));
        Assert.Equal("ms-appx:///Assets/ding.wav", audio.Attribute("src")?.Value);
        Assert.Null(audio.Attribute("silent"));
    }


    [Fact]
    public void Sound_ChannelNone_IsSilent()
        => Assert.Equal("true", Build(Basic(), new Channel { Identifier = "c", Sound = ChannelSound.None }).Element("audio")?.Attribute("silent")?.Value);


    [Fact]
    public void Sound_ChannelHigh_LoopsTheAlarm()
    {
        var audio = Build(Basic(), new Channel { Identifier = "c", Sound = ChannelSound.High }).Element("audio")!;
        Assert.Equal("ms-winsoundevent:Notification.Looping.Alarm", audio.Attribute("src")?.Value);
        Assert.Equal("true", audio.Attribute("loop")?.Value);
    }


    [Fact]
    public void Sound_ChannelCustom_UsesItsPath()
        => Assert.Equal(
            "ms-appx:///Assets/custom.wav",
            Build(Basic(), new Channel { Identifier = "c", Sound = ChannelSound.Custom, CustomSoundPath = "ms-appx:///Assets/custom.wav" }).Element("audio")?.Attribute("src")?.Value
        );


    [Fact]
    public void Sound_ChannelDefault_LeavesWindowsDefault()
        => Assert.Empty(Build(Basic()).Elements("audio"));


    [Theory]
    [InlineData(NotificationPresentation.Hidden, true)]
    [InlineData(NotificationPresentation.Sound | NotificationPresentation.Badge, true)]
    [InlineData(NotificationPresentation.List, false)]
    [InlineData(NotificationPresentation.Banner, false)]
    public void Hidden_WithoutBannerOrList(NotificationPresentation presentation, bool expected)
        => Assert.Equal(expected, WindowsToastXml.IsHidden(presentation));
}
