using System;
using System.Linq;
using Foundation;
using Shiny.Locations;
using UserNotifications;

namespace Shiny.Notifications;


public static class ApplePlatformExtensions
{
    /// <summary>
    /// The userInfo key holding the serialized Shiny notification. Keys starting with "shiny." are reserved and never
    /// show up in <see cref="Notification.Payload"/>.
    /// </summary>
    internal const string NotificationKey = "shiny.notification";
    internal const string ReservedPrefix = "shiny.";

    // an occurrence scheduled on its own (a repeat the OS can't repeat) is "<id>#<unix seconds of the occurrence>"
    internal const char OccurrenceSeparator = '#';


    public static AppleNotification FromNative(this UNNotificationRequest native)
        => native.FromNative(null);


    /// <summary>
    /// The Shiny notification behind a request - the stored one when Shiny sent it (and <paramref name="serializer"/> is
    /// given), otherwise rebuilt from the request's content and trigger.
    /// </summary>
    public static AppleNotification FromNative(this UNNotificationRequest native, ISerializer? serializer)
    {
        TryParseIdentifier(native.Identifier, out var id, out _);

        var stored = TryGetStored(native, serializer);
        if (stored != null)
        {
            stored.Id = id;
            return stored;
        }

        var shiny = new AppleNotification
        {
            Id = id,
            Title = native.Content?.Title,
            Message = native.Content?.Body,
            Payload = GetPayload(native.Content?.UserInfo),
            BadgeCount = native.Content?.Badge?.Int32Value,
            Channel = native.Content?.CategoryIdentifier,
            Thread = native.Content?.ThreadIdentifier.IsEmpty() == false ? native.Content!.ThreadIdentifier : null,
            TargetContentIdentifier = native.Content?.TargetContentIdentifier,
            Subtitle = native.Content?.Subtitle.IsEmpty() == false ? native.Content!.Subtitle : null
        };

        if (OperatingSystem.IsIOSVersionAtLeast(16) || OperatingSystem.IsMacCatalystVersionAtLeast(16))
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
                if (dc.Weekday >= 1 && dc.Weekday < 8)
                    shiny.RepeatInterval.DayOfWeek = (DayOfWeek)(int)(dc.Weekday - 1);

                if (dc.Day >= 1 && dc.Day <= 31)
                    shiny.RepeatInterval.DayOfMonth = (int)dc.Day;

                if (dc.Month >= 1 && dc.Month <= 12)
                    shiny.RepeatInterval.Month = (int)dc.Month;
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
#if IOS && !MACCATALYST
        // location triggers take a CLCircularRegion - deprecated for region monitoring, not for these triggers
#pragma warning disable CA1416, CA1422
        else if (native.Trigger is UNLocationNotificationTrigger { Region: CoreLocation.CLCircularRegion region } location)
        {
            shiny.Geofence = new GeofenceTrigger
            {
                Center = new Position(region.Center.Latitude, region.Center.Longitude),
                Radius = Distance.FromMeters(region.Radius),
                Repeat = location.Repeats,
                NotifyOnEntry = region.NotifyOnEntry,
                NotifyOnExit = region.NotifyOnExit
            };
        }
#pragma warning restore CA1416, CA1422
#endif
        return shiny;
    }


    public static NotificationResponse FromNative(this UNNotificationResponse native)
        => native.FromNative(null);


    public static NotificationResponse FromNative(this UNNotificationResponse native, ISerializer? serializer)
    {
        var shiny = native.Notification.Request.FromNative(serializer);

        return native is UNTextInputNotificationResponse textResponse
            ? new NotificationResponse(shiny, textResponse.ActionIdentifier, textResponse.UserText)
            : new NotificationResponse(shiny, native.ActionIdentifier, null);
    }


    /// <summary>
    /// The notification id of a request identifier - "&lt;id&gt;", or "&lt;id&gt;#&lt;occurrence&gt;" for an occurrence
    /// scheduled on its own. False for a request Shiny didn't name (id is then 0).
    /// </summary>
    internal static bool TryParseIdentifier(string? identifier, out int id, out long? occurrence)
    {
        id = 0;
        occurrence = null;
        if (identifier.IsEmpty())
            return false;

        var index = identifier!.IndexOf(OccurrenceSeparator);
        if (index < 0)
            return Int32.TryParse(identifier, out id);

        if (!Int32.TryParse(identifier.AsSpan(0, index), out id))
            return false;

        if (Int64.TryParse(identifier.AsSpan(index + 1), out var o))
            occurrence = o;

        return true;
    }


    /// <summary>
    /// True when <paramref name="identifier"/> is notification <paramref name="id"/> or one of its occurrences
    /// </summary>
    internal static bool IsFor(string? identifier, int id)
        => TryParseIdentifier(identifier, out var parsed, out _) && parsed == id;


    internal static string GetOccurrenceIdentifier(int id, DateTimeOffset at)
        => $"{id}{OccurrenceSeparator}{at.ToUnixTimeSeconds()}";


    internal static DateTimeOffset? GetOccurrenceTime(string identifier)
    {
        TryParseIdentifier(identifier, out _, out var occurrence);
        return occurrence == null ? null : DateTimeOffset.FromUnixTimeSeconds(occurrence.Value);
    }


    internal static AppleNotification? TryGetStored(UNNotificationRequest native, ISerializer? serializer)
    {
        if (serializer == null)
            return null;

        var userInfo = native.Content?.UserInfo;
        if (userInfo == null)
            return null;

        var value = userInfo[NotificationKey] as NSString;
        if (value == null)
            return null;

        try
        {
            return serializer.Deserialize<AppleNotification>(value.ToString());
        }
        catch
        {
            // not readable (an older version wrote it) - rebuilt from the request instead
            return null;
        }
    }


    static System.Collections.Generic.IDictionary<string, string> GetPayload(NSDictionary? userInfo)
    {
        if (userInfo == null)
            return new System.Collections.Generic.Dictionary<string, string>(0);

        return userInfo
            .FromNsDictionary()
            .Where(x => !x.Key.StartsWith(ReservedPrefix, StringComparison.Ordinal))
            .ToDictionary(x => x.Key, x => x.Value);
    }
}
