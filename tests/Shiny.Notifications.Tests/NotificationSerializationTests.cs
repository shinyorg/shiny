using System;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Shiny.Notifications.Tests;


// stored notifications go through the source-generated context - a property it can't round-trip makes the repository
// drop the record when it is read back
public class NotificationSerializationTests
{
    [Fact]
    public void RepeatingNotification_RoundTrips()
    {
        var notification = new Notification
        {
            Id = 5,
            Title = "Daily",
            RepeatInterval = new IntervalTrigger
            {
                TimeOfDay = new TimeSpan(9, 30, 0),
                DayOfWeek = DayOfWeek.Monday,
                TimeProvider = new FakeTimeProvider()
            }
        };

        var json = JsonSerializer.Serialize(notification, ShinyNotificationsJsonContext.Default.Notification);
        Assert.DoesNotContain("TimeProvider", json, StringComparison.OrdinalIgnoreCase);

        var back = JsonSerializer.Deserialize(json, ShinyNotificationsJsonContext.Default.Notification)!;
        Assert.Equal(5, back.Id);
        Assert.NotNull(back.RepeatInterval);
        Assert.Equal(new TimeSpan(9, 30, 0), back.RepeatInterval!.TimeOfDay);
        Assert.Equal(DayOfWeek.Monday, back.RepeatInterval.DayOfWeek);
        Assert.Same(TimeProvider.System, back.RepeatInterval.TimeProvider);
    }


    [Fact]
    public void IntervalNotification_RoundTrips()
    {
        var notification = new Notification
        {
            Id = 6,
            RepeatInterval = new IntervalTrigger { Interval = TimeSpan.FromMinutes(15) }
        };

        var json = JsonSerializer.Serialize(notification, ShinyNotificationsJsonContext.Default.Notification);
        var back = JsonSerializer.Deserialize(json, ShinyNotificationsJsonContext.Default.Notification)!;

        Assert.Equal(TimeSpan.FromMinutes(15), back.RepeatInterval!.Interval);
    }
}
