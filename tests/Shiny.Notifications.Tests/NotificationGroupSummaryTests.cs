using System.Globalization;
using Xunit;

namespace Shiny.Notifications.Tests;


public class NotificationGroupSummaryTests
{
    static GroupedNotification N(int id, string? group, long time, string? title = "T", string? message = "M", string? channel = "c")
        => new(id, group, title, message, time, channel);


    [Fact]
    public void SingleNotification_NoSummary()
    {
        var plan = NotificationGroupSummary.Plan([], "chat", false, N(1, "chat", 10), null, 5);
        Assert.Equal(GroupSummaryAction.None, plan.Action);
        Assert.Equal(1, plan.Count);
    }


    [Fact]
    public void SecondNotification_PostsSummary_EvenBeforeAndroidListsIt()
    {
        // Android's active list can lag behind Notify - the posted notification is counted from the argument
        var plan = NotificationGroupSummary.Plan([N(1, "chat", 10)], "chat", false, N(2, "chat", 20), null, 5);
        Assert.Equal(GroupSummaryAction.Post, plan.Action);
        Assert.Equal(2, plan.Count);
    }


    [Fact]
    public void PostedNotification_AlreadyListed_IsNotCountedTwice()
    {
        var plan = NotificationGroupSummary.Plan([N(1, "chat", 10), N(2, "chat", 15)], "chat", false, N(2, "chat", 20), null, 5);
        Assert.Equal(2, plan.Count);
    }


    [Fact]
    public void OtherGroupsAndUngrouped_AreIgnored()
    {
        var active = new[] { N(1, "other", 10), N(2, null, 11), N(3, "chat", 12) };
        var plan = NotificationGroupSummary.Plan(active, "chat", false, N(4, "chat", 20), null, 5);
        Assert.Equal(2, plan.Count);
    }


    [Fact]
    public void Lines_AreNewestFirst_AndCapped()
    {
        var active = new[] { N(1, "g", 10, "A", "1"), N(2, "g", 30, "B", "2"), N(3, "g", 20, "C", "3") };
        var plan = NotificationGroupSummary.Plan(active, "g", true, N(4, "g", 40, "D", "4", "newest-channel"), null, 3);

        Assert.Equal(["D: 4", "B: 2", "C: 3"], plan.Lines);
        Assert.Equal(4, plan.Count);
        Assert.Equal("newest-channel", plan.ChannelId);
    }


    [Fact]
    public void RemovingDownToOne_KeepsTheShowingSummary()
    {
        // cancelling a summary on Android also cancels its children
        var plan = NotificationGroupSummary.Plan([N(1, "g", 10), N(2, "g", 20)], "g", true, null, 2, 5);
        Assert.Equal(GroupSummaryAction.Post, plan.Action);
        Assert.Equal(1, plan.Count);
    }


    [Fact]
    public void RemovingTheLast_CancelsTheSummary_EvenWhileAndroidStillListsIt()
    {
        var plan = NotificationGroupSummary.Plan([N(1, "g", 10)], "g", true, null, 1, 5);
        Assert.Equal(GroupSummaryAction.Cancel, plan.Action);
        Assert.Equal(0, plan.Count);
    }


    [Fact]
    public void EmptyGroupWithoutSummary_DoesNothing()
    {
        var plan = NotificationGroupSummary.Plan([], "g", false, null, 1, 5);
        Assert.Equal(GroupSummaryAction.None, plan.Action);
    }


    [Fact]
    public void SummaryId_IsStable()
    {
        // FNV-1a, not String.GetHashCode (randomized per process) - a summary must be found again after a restart
        Assert.Equal(NotificationGroupSummary.GetSummaryId("chat"), NotificationGroupSummary.GetSummaryId("chat"));
        Assert.Equal(unchecked((int)2166136261), NotificationGroupSummary.GetSummaryId(""));
        Assert.Equal(unchecked((int)0xe40c292c), NotificationGroupSummary.GetSummaryId("a"));
        Assert.NotEqual(NotificationGroupSummary.GetSummaryId("chat"), NotificationGroupSummary.GetSummaryId("chats"));
    }


    [Theory]
    [InlineData("Ada", "hi", "Ada: hi")]
    [InlineData("Ada", null, "Ada")]
    [InlineData(null, "hi", "hi")]
    [InlineData(" ", " ", "")]
    public void FormatLine(string? title, string? message, string expected)
        => Assert.Equal(expected, NotificationGroupSummary.FormatLine(title, message));


    [Fact]
    public void FormatSummaryText()
    {
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            Assert.Equal("3 new notifications", NotificationGroupSummary.FormatSummaryText("{0} new notifications", 3));
            Assert.Equal("3 nouveaux messages", NotificationGroupSummary.FormatSummaryText("{0} nouveaux messages", 3));
            Assert.Equal("broken {", NotificationGroupSummary.FormatSummaryText("broken {", 3));
            Assert.Equal("3", NotificationGroupSummary.FormatSummaryText(null, 3));
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }
}
