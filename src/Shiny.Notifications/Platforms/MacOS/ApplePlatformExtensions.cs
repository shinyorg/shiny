using System;
using UserNotifications;

namespace Shiny.Notifications;


public static class ApplePlatformExtensions
{
    public static AppleNotification FromNative(this UNNotificationRequest native)
    {
        var id = 0;
        Int32.TryParse(native.Identifier, out id);

        var shiny = new AppleNotification
        {
            Id = id,
            Title = native.Content?.Title,
            Message = native.Content?.Body,
            Payload = native.Content?.UserInfo?.FromNsDictionary(),
            BadgeCount = native.Content?.Badge?.Int32Value,
            Channel = native.Content?.CategoryIdentifier,
            TargetContentIdentifier = native.Content?.TargetContentIdentifier,
            Subtitle = native.Content?.Subtitle
        };


        // RelevanceScore is macOS 12, FilterCriteria macOS 13 (iOS 15 / 16)
        if (OperatingSystem.IsMacOSVersionAtLeast(13))
        {
            if (native.Content?.RelevanceScore > 0)
                shiny.RelevanceScore = native.Content!.RelevanceScore!;

            shiny.FilterCriteria = native.Content?.FilterCriteria!;
        }

        if (native.Trigger is UNCalendarNotificationTrigger calendar)
        {
            if (!calendar.Repeats)
            {
                shiny.ScheduleDate = calendar.NextTriggerDate?.ToDateTime() ?? DateTime.Now;
            }
            else
            {
                var dc = calendar.DateComponents;

                shiny.RepeatInterval = new IntervalTrigger
                {
                    TimeOfDay = new TimeSpan(
                        (int)dc.Hour,
                        (int)dc.Minute,
                        (int)dc.Second
                    )
                };
                if (dc.Weekday < 8)
                {
                    shiny.RepeatInterval.DayOfWeek = (DayOfWeek)(int)(dc.Weekday - 1);
                }
            }
        }
        else if (native.Trigger is UNTimeIntervalNotificationTrigger interval)
        {
            // a one-shot interval trigger (scheduled by app code or another library) has no next date once delivered
            if (interval.Repeats)
            {
                shiny.RepeatInterval = new IntervalTrigger
                {
                    Interval = TimeSpan.FromSeconds(interval.TimeInterval)
                };
            }
            var next = interval.NextTriggerDate;
            if (next != null)
                shiny.ScheduleDate = next.ToDateTime();
        }
        return shiny;
    }


    public static NotificationResponse FromNative(this UNNotificationResponse native)
    {
        var shiny = native.Notification.Request.FromNative();
        NotificationResponse response = default;

        if (native is UNTextInputNotificationResponse textResponse)
        {
            response = new NotificationResponse(
                shiny,
                textResponse.ActionIdentifier,
                textResponse.UserText
            );
        }
        else
        {
            response = new NotificationResponse(shiny, native.ActionIdentifier, null);
        }
        return response;
    }
}
