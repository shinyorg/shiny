using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shiny.Notifications;
using Xunit;

namespace Shiny.Notifications.Tests;


public class LinuxNotificationGapTests
{
    static readonly DateTimeOffset Now = new(2026, 9, 15, 10, 0, 0, TimeSpan.Zero);

    static FakeTimeProvider Clock()
    {
        var clock = new FakeTimeProvider(Now);
        clock.SetLocalTimeZone(TimeZoneInfo.Utc);
        return clock;
    }


    static NotificationManager CreateManager()
    {
        var services = new ServiceCollection().BuildServiceProvider();
        return new NotificationManager(
            services,
            new ChannelManager(NullLogger<ChannelManager>.Instance),
            NullLogger<NotificationManager>.Instance
        );
    }


    [Fact]
    public void StartAt_AnchorsFirstFire()
    {
        var clock = Clock();
        var trigger = new IntervalTrigger
        {
            Interval = TimeSpan.FromHours(1),
            StartAt = Now.AddDays(2),
            TimeProvider = clock
        };

        Assert.Equal(Now.AddDays(2), NotificationManager.GetNextFire(trigger));
    }


    [Fact]
    public void EndAt_PassedLastOccurrence_IsFinished()
    {
        var clock = Clock();
        var trigger = new IntervalTrigger
        {
            Interval = TimeSpan.FromHours(1),
            EndAt = Now.AddMinutes(90),
            TimeProvider = clock
        };

        Assert.Equal(Now.AddHours(1), NotificationManager.GetNextFire(trigger));

        clock.Advance(TimeSpan.FromHours(1));
        Assert.Null(NotificationManager.GetNextFire(trigger));
        Assert.Throws<InvalidOperationException>(() => NotificationManager.CalculateNextFire(trigger));
    }


    [Fact]
    public void Monthly_FiresOnDayOfMonth()
    {
        var trigger = new IntervalTrigger
        {
            DayOfMonth = 1,
            TimeOfDay = new TimeSpan(9, 0, 0),
            TimeProvider = Clock()
        };

        Assert.Equal(new DateTimeOffset(2026, 10, 1, 9, 0, 0, TimeSpan.Zero), NotificationManager.GetNextFire(trigger));
    }


    [Fact]
    public void Yearly_FiresOnMonthAndDay()
    {
        var trigger = new IntervalTrigger
        {
            Month = 3,
            DayOfMonth = 14,
            TimeOfDay = new TimeSpan(8, 0, 0),
            TimeProvider = Clock()
        };

        Assert.Equal(new DateTimeOffset(2027, 3, 14, 8, 0, 0, TimeSpan.Zero), NotificationManager.GetNextFire(trigger));
    }


    [Fact]
    public void Body_AppendsSubtitleAfterBlankLine()
    {
        Assert.Equal("message", NotificationManager.BuildBody(new Notification { Message = "message" }));
        Assert.Equal("message\n\nsub", NotificationManager.BuildBody(new Notification { Message = "message", Subtitle = "sub" }));
    }


    [Fact]
    public void ExpireTimeout_IsExpiresAfterInMilliseconds()
    {
        Assert.Equal(-1, NotificationManager.GetExpireTimeout(new Notification { Message = "m" }));
        Assert.Equal(30_000, NotificationManager.GetExpireTimeout(new Notification { Message = "m", ExpiresAfter = TimeSpan.FromSeconds(30) }));
        Assert.Equal(Int32.MaxValue, NotificationManager.GetExpireTimeout(new Notification { Message = "m", ExpiresAfter = TimeSpan.FromDays(100) }));
    }


    [Fact]
    public void Silent_IsLowUrgency()
    {
        var channel = new Channel { Identifier = "high", Importance = ChannelImportance.High };
        var loud = new Notification { Message = "m" };
        var silent = new Notification { Message = "m", Silent = true };

        Assert.Equal(2, NotificationManager.GetUrgency(loud, channel, loud.GetProposedPresentation(NotificationPresentation.Default)));
        Assert.Equal(0, NotificationManager.GetUrgency(silent, channel, silent.GetProposedPresentation(NotificationPresentation.Default)));
    }


    [Fact]
    public void Sound_FilePathIsSoundFile_NameIsSoundName()
    {
        var channel = Channel.Default;

        Assert.Null(NotificationManager.GetSoundHint(new Notification { Message = "m" }, channel));
        Assert.Equal(("sound-file", "/usr/share/sounds/ding.oga"), NotificationManager.GetSoundHint(new Notification { Message = "m", Sound = "/usr/share/sounds/ding.oga" }, channel));
        Assert.Equal(("sound-file", "/tmp/a.oga"), NotificationManager.GetSoundHint(new Notification { Message = "m", Sound = "file:///tmp/a.oga" }, channel));
        Assert.Equal(("sound-name", "message-new-instant"), NotificationManager.GetSoundHint(new Notification { Message = "m", Sound = "message-new-instant" }, channel));
    }


    [Fact]
    public async Task FinishedRepeat_IsNotPending()
    {
        var manager = CreateManager();
        await manager.Send(new Notification
        {
            Id = 5,
            Message = "m",
            RepeatInterval = new IntervalTrigger
            {
                DayOfMonth = 1,
                TimeOfDay = new TimeSpan(9, 0, 0),
                EndAt = Now.AddDays(5),
                TimeProvider = Clock()
            }
        });

        Assert.Empty(await manager.GetPendingNotifications());
    }


    [Fact]
    public async Task CancelScope_PendingOnly_And_DisplayedOnly()
    {
        var manager = CreateManager();
        await manager.Send(new Notification
        {
            Id = 7,
            Message = "m",
            ScheduleDate = DateTimeOffset.UtcNow.AddHours(1)
        });
        Assert.Single(await manager.GetPendingNotifications());

        await manager.Cancel(7, CancelScope.DisplayedOnly);
        Assert.Single(await manager.GetPendingNotifications());

        await manager.Cancel(7, CancelScope.Pending);
        Assert.Empty(await manager.GetPendingNotifications());
        Assert.Empty(await manager.GetDeliveredNotifications());
    }


    [Fact]
    public async Task LaunchResponse_And_OpenSettings_AreUnsupported()
    {
        var manager = CreateManager();
        Assert.Null(manager.LaunchResponse);
        Assert.False(await manager.OpenSettings());
    }


    // GNOME Shell ignores expire_timeout, so Shiny closes an expiring notification itself
    [Fact]
    public void ExpiryDelay_NoExpiry_IsNull()
        => Assert.Null(NotificationManager.GetExpiryDelay(new Notification { Message = "m" }));


    [Fact]
    public void ExpiryDelay_IsExpiresAfter()
        => Assert.Equal(TimeSpan.FromSeconds(30), NotificationManager.GetExpiryDelay(new Notification { Message = "m", ExpiresAfter = TimeSpan.FromSeconds(30) }));


    [Fact]
    public void ExpiryDelay_ZeroOrNegative_ClosesAtOnce()
        => Assert.Equal(TimeSpan.Zero, NotificationManager.GetExpiryDelay(new Notification { Message = "m", ExpiresAfter = TimeSpan.FromSeconds(-1) }));


    [Fact]
    public void ExpiryDelay_PastTheTimerLimit_IsNull()
        => Assert.Null(NotificationManager.GetExpiryDelay(new Notification { Message = "m", ExpiresAfter = TimeSpan.FromDays(60) }));
}
