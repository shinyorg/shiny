using Xunit;

namespace Shiny.Notifications.Tests;


// The decisions the Apple (iOS / Mac Catalyst and macOS) and Android notification managers make, pulled off the
// native APIs so both Apple copies share one implementation. tests/Shiny.DeviceTests (NotificationFeatureTests)
// checks the native side - that UserNotifications and NotificationManager really get these values.
public class AppleNotificationRuleTests
{
    static readonly DateTimeOffset Now = new(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);


    // Apple's documented UNNotificationInterruptionLevel values. 7.4.0 mapped through the binding's original enum
    // members, which carry different values, and delivered Critical channels as Active
    [Theory]
    [InlineData((int)AppleInterruptionLevel.Passive, 0)]
    [InlineData((int)AppleInterruptionLevel.Active, 1)]
    [InlineData((int)AppleInterruptionLevel.TimeSensitive, 2)]
    [InlineData((int)AppleInterruptionLevel.Critical, 3)]
    public void InterruptionLevel_HasApplesRawValues(int level, long raw)
        => Assert.Equal(raw, (long)(AppleInterruptionLevel)level);


    [Theory]
    [InlineData(ChannelImportance.Low, (int)AppleInterruptionLevel.Passive)]
    [InlineData(ChannelImportance.Normal, (int)AppleInterruptionLevel.Active)]
    [InlineData(ChannelImportance.High, (int)AppleInterruptionLevel.TimeSensitive)]
    [InlineData(ChannelImportance.Critical, (int)AppleInterruptionLevel.Critical)]
    public void InterruptionLevel_FollowsImportance_WithABanner(ChannelImportance importance, int expected)
        => Assert.Equal((AppleInterruptionLevel)expected, AppleNotificationRules.GetInterruptionLevel(importance, NotificationPresentation.Default));


    [Theory]
    [InlineData(ChannelImportance.Normal)]
    [InlineData(ChannelImportance.High)]
    [InlineData(ChannelImportance.Critical)]
    public void InterruptionLevel_IsPassive_WithoutABanner(ChannelImportance importance)
        => Assert.Equal(
            AppleInterruptionLevel.Passive,
            AppleNotificationRules.GetInterruptionLevel(importance, NotificationPresentation.List | NotificationPresentation.Badge)
        );


    [Fact]
    public void ByOccurrence_OpenEndedCalendarRepeat_IsNative()
        => Assert.False(AppleNotificationRules.IsScheduledByOccurrence(new IntervalTrigger { TimeOfDay = TimeSpan.FromHours(9) }, Now));


    [Fact]
    public void ByOccurrence_OpenEndedInterval_IsNative()
        => Assert.False(AppleNotificationRules.IsScheduledByOccurrence(new IntervalTrigger { Interval = TimeSpan.FromHours(1) }, Now));


    [Fact]
    public void ByOccurrence_EndAt_IsExpanded()
        => Assert.True(AppleNotificationRules.IsScheduledByOccurrence(
            new IntervalTrigger { TimeOfDay = TimeSpan.FromHours(9), EndAt = Now.AddDays(30) },
            Now
        ));


    [Fact]
    public void ByOccurrence_AnchoredInterval_IsExpanded_EvenOnceStarted()
        => Assert.True(AppleNotificationRules.IsScheduledByOccurrence(
            new IntervalTrigger { Interval = TimeSpan.FromHours(6), StartAt = Now.AddDays(-1) },
            Now
        ));


    [Fact]
    public void ByOccurrence_CalendarStartAtAhead_IsExpanded_ThenNative()
    {
        var trigger = new IntervalTrigger { TimeOfDay = TimeSpan.FromHours(9), StartAt = Now.AddDays(3) };
        Assert.True(AppleNotificationRules.IsScheduledByOccurrence(trigger, Now));
        Assert.False(AppleNotificationRules.IsScheduledByOccurrence(trigger, Now.AddDays(4)));
    }


    static IntervalTrigger Hourly(DateTimeOffset? endAt = null) => new()
    {
        Interval = TimeSpan.FromHours(1),
        StartAt = Now.AddMinutes(30),
        EndAt = endAt
    };


    [Fact]
    public void TopUp_NothingScheduled_FillsToTheMax()
    {
        var plan = AppleNotificationRules.PlanTopUp(Hourly(), [], Now, 16);
        Assert.Equal(16, plan.Add.Count);
        Assert.Equal(Now.AddMinutes(30), plan.Add[0]);
        Assert.False(plan.Finished);
    }


    [Fact]
    public void TopUp_ContinuesAfterTheLastScheduled()
    {
        var scheduled = new[] { Now.AddMinutes(30), Now.AddMinutes(90), Now.AddMinutes(150) };
        var plan = AppleNotificationRules.PlanTopUp(Hourly(), scheduled, Now, 5);

        Assert.Equal([Now.AddMinutes(210), Now.AddMinutes(270)], plan.Add);
    }


    [Fact]
    public void TopUp_Full_AddsNothing()
    {
        var scheduled = Enumerable.Range(0, 4).Select(i => Now.AddMinutes(30 + 60 * i)).ToArray();
        var plan = AppleNotificationRules.PlanTopUp(Hourly(), scheduled, Now, 4);
        Assert.Empty(plan.Add);
        Assert.False(plan.Finished);
    }


    [Fact]
    public void TopUp_StopsAtEndAt()
    {
        var plan = AppleNotificationRules.PlanTopUp(Hourly(Now.AddHours(3)), [], Now, 16);
        Assert.Equal(3, plan.Add.Count);
        Assert.All(plan.Add, x => Assert.True(x <= Now.AddHours(3)));
    }


    [Fact]
    public void TopUp_PastEndAt_NothingPending_IsFinished()
    {
        var plan = AppleNotificationRules.PlanTopUp(Hourly(Now.AddHours(3)), [], Now.AddHours(4), 16);
        Assert.Empty(plan.Add);
        Assert.True(plan.Finished);
    }


    [Fact]
    public void TopUp_PastEndAt_StillPending_IsNotFinished()
    {
        var plan = AppleNotificationRules.PlanTopUp(Hourly(Now.AddHours(3)), [Now.AddHours(2.5)], Now.AddHours(2), 16);
        Assert.Empty(plan.Add);
        Assert.False(plan.Finished);
    }


    [Fact]
    public void TopUp_LastScheduledInThePast_ContinuesFromNow()
    {
        var later = Now.AddDays(2);
        var plan = AppleNotificationRules.PlanTopUp(Hourly(), [Now.AddMinutes(30)], later, 2);
        Assert.Single(plan.Add);
        Assert.True(plan.Add[0] > later);
    }


    [Theory]
    [InlineData(10, 0, 0, 10)]   // plenty of room
    [InlineData(10, 60, 0, 4)]   // room for 4
    [InlineData(10, 64, 0, 1)]   // full, nothing of this one pending yet - still gets one
    [InlineData(10, 64, 3, 0)]   // full, already has some pending
    [InlineData(10, 70, 0, 1)]   // over the limit (requests from elsewhere)
    [InlineData(0, 0, 0, 0)]     // nothing wanted
    public void ScheduleCount_RespectsThe64Limit(int wanted, int pendingTotal, int mine, int expected)
        => Assert.Equal(expected, AppleNotificationRules.GetScheduleCount(wanted, pendingTotal, mine));


    [Fact]
    public void LaunchResponse_BeforeFirstActive_Counts()
        => Assert.True(AppleNotificationRules.IsLaunchResponse(false, null, Now));


    [Fact]
    public void LaunchResponse_WithinTheWindow_Counts()
        => Assert.True(AppleNotificationRules.IsLaunchResponse(false, Now, Now.AddSeconds(4)));


    [Fact]
    public void LaunchResponse_AfterTheWindow_DoesNotCount()
        => Assert.False(AppleNotificationRules.IsLaunchResponse(false, Now, Now.AddSeconds(5)));


    [Fact]
    public void LaunchResponse_AfterBackgrounding_NeverCounts()
        => Assert.False(AppleNotificationRules.IsLaunchResponse(true, null, Now));


    [Theory]
    [InlineData(false, -1, 1, false)] // first state seen - not a change
    [InlineData(true, 1, 1, false)]
    [InlineData(true, 1, 2, true)]
    public void AccessChanged(bool known, int previous, int current, bool expected)
        => Assert.Equal(expected, AppleNotificationRules.ShouldRaiseAccessChanged(known, previous, current));


    [Fact]
    public void OccurrenceIdentifier_RoundTrips()
    {
        var at = new DateTimeOffset(2026, 7, 4, 12, 30, 0, TimeSpan.Zero);
        var identifier = AppleNotificationRules.GetOccurrenceIdentifier(42, at);

        Assert.Equal("42#" + at.ToUnixTimeSeconds(), identifier);
        Assert.True(AppleNotificationRules.IsOccurrence(identifier));
        Assert.True(AppleNotificationRules.IsFor(identifier, 42));
        Assert.False(AppleNotificationRules.IsFor(identifier, 4));
        Assert.Equal(at, AppleNotificationRules.GetOccurrenceTime(identifier));

        Assert.True(AppleNotificationRules.TryParseIdentifier(identifier, out var id, out var occurrence));
        Assert.Equal(42, id);
        Assert.Equal(at.ToUnixTimeSeconds(), occurrence);
    }


    [Fact]
    public void PlainIdentifier_IsNotAnOccurrence()
    {
        Assert.False(AppleNotificationRules.IsOccurrence("42"));
        Assert.True(AppleNotificationRules.IsFor("42", 42));
        Assert.Null(AppleNotificationRules.GetOccurrenceTime("42"));
    }


    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("com.other.app.notification")]
    [InlineData("#123")]
    public void ForeignIdentifier_IsNotShinys(string? identifier)
    {
        Assert.False(AppleNotificationRules.TryParseIdentifier(identifier, out var id, out _));
        Assert.Equal(0, id);
        Assert.False(AppleNotificationRules.IsFor(identifier, 0));
    }
}


public class AndroidNotificationRuleTests
{
    [Theory]
    [InlineData((int)AlarmModeRequest.Auto, true, (int)AlarmCall.SetExactAndAllowWhileIdle)]
    [InlineData((int)AlarmModeRequest.Auto, false, (int)AlarmCall.SetAndAllowWhileIdle)]
    [InlineData((int)AlarmModeRequest.Inexact, true, (int)AlarmCall.Set)]
    [InlineData((int)AlarmModeRequest.Inexact, false, (int)AlarmCall.Set)]
    [InlineData((int)AlarmModeRequest.InexactAllowWhileIdle, false, (int)AlarmCall.SetAndAllowWhileIdle)]
    [InlineData((int)AlarmModeRequest.Exact, true, (int)AlarmCall.SetExact)]
    [InlineData((int)AlarmModeRequest.Exact, false, (int)AlarmCall.SetAndAllowWhileIdle)]
    [InlineData((int)AlarmModeRequest.ExactAllowWhileIdle, true, (int)AlarmCall.SetExactAndAllowWhileIdle)]
    [InlineData((int)AlarmModeRequest.ExactAllowWhileIdle, false, (int)AlarmCall.SetAndAllowWhileIdle)]
    [InlineData((int)AlarmModeRequest.AlarmClock, true, (int)AlarmCall.SetAlarmClock)]
    [InlineData((int)AlarmModeRequest.AlarmClock, false, (int)AlarmCall.SetAndAllowWhileIdle)]
    public void AlarmCall_ForMode(int mode, bool canExact, int expected)
        => Assert.Equal((AlarmCall)expected, AndroidNotificationRules.GetAlarmCall((AlarmModeRequest)mode, canExact));


    // without exact alarm access an exact call throws SecurityException - never pick one
    [Theory]
    [InlineData((int)AlarmModeRequest.Auto)]
    [InlineData((int)AlarmModeRequest.Inexact)]
    [InlineData((int)AlarmModeRequest.InexactAllowWhileIdle)]
    [InlineData((int)AlarmModeRequest.Exact)]
    [InlineData((int)AlarmModeRequest.ExactAllowWhileIdle)]
    [InlineData((int)AlarmModeRequest.AlarmClock)]
    public void AlarmCall_WithoutExactAccess_IsNeverExact(int mode)
        => Assert.DoesNotContain(
            AndroidNotificationRules.GetAlarmCall((AlarmModeRequest)mode, false),
            new[] { AlarmCall.SetExact, AlarmCall.SetExactAndAllowWhileIdle, AlarmCall.SetAlarmClock }
        );


    [Theory]
    [InlineData((int)AlarmModeRequest.Exact, false, true)]
    [InlineData((int)AlarmModeRequest.AlarmClock, false, true)]
    [InlineData((int)AlarmModeRequest.Exact, true, false)]
    [InlineData((int)AlarmModeRequest.Auto, false, false)]   // Auto never asked for exact
    [InlineData((int)AlarmModeRequest.Inexact, false, false)]
    public void ExactFallback(int mode, bool canExact, bool expected)
        => Assert.Equal(expected, AndroidNotificationRules.IsExactFallback((AlarmModeRequest)mode, canExact));


    [Theory]
    [InlineData(true, true, true, true, (int)AndroidStyleChoice.Conversation)]
    [InlineData(false, true, true, true, (int)AndroidStyleChoice.BigPicture)]
    [InlineData(false, false, true, true, (int)AndroidStyleChoice.Inbox)]
    [InlineData(false, false, false, true, (int)AndroidStyleChoice.BigText)]
    [InlineData(false, false, false, false, (int)AndroidStyleChoice.None)]
    public void Style_Precedence(bool sender, bool image, bool inbox, bool bigText, int expected)
        => Assert.Equal((AndroidStyleChoice)expected, AndroidNotificationRules.GetStyle(sender, image, inbox, bigText));


    [Theory]
    [InlineData(NotificationPresentation.Default, false)]
    [InlineData(NotificationPresentation.Banner | NotificationPresentation.List, true)]   // no sound
    [InlineData(NotificationPresentation.Sound | NotificationPresentation.List, true)]    // no heads-up
    [InlineData(NotificationPresentation.List | NotificationPresentation.Badge, true)]    // Silent
    public void Silent_WithoutSoundOrBanner(NotificationPresentation presentation, bool expected)
        => Assert.Equal(expected, AndroidNotificationRules.IsSilent(presentation));


    [Theory]
    [InlineData(NotificationPresentation.Default, true)]
    [InlineData(NotificationPresentation.Banner | NotificationPresentation.Sound, false)]
    public void Badge(NotificationPresentation presentation, bool expected)
        => Assert.Equal(expected, AndroidNotificationRules.ShowsBadge(presentation));
}
