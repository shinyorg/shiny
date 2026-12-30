namespace Shiny.DeviceTests.Tests;


/// <summary>
/// Reads back what Shiny actually handed the OS - UNUserNotificationCenter's requests on Apple, NotificationManager's
/// active notifications and channels on Android - so a test checks the native result, not Shiny's own view of it.
/// </summary>
public static class NativeNotifications
{
#if IOS || MACCATALYST
    public record Calendar(int? Year, int? Month, int? Day, int? Hour, int? Minute, int? Weekday, bool Repeats);
    public record Region(bool NotifyOnEntry, bool NotifyOnExit, bool Repeats);
    public record Request(string Identifier, long InterruptionLevel, string Subtitle, Calendar? Calendar, Region? Region);


    public static async Task<IReadOnlyList<Request>> GetPendingAsync()
    {
        var pending = await UserNotifications.UNUserNotificationCenter.Current
            .GetPendingNotificationRequestsAsync()
            .ConfigureAwait(false);

        return pending.Select(ToRequest).ToList();
    }


    public static async Task<IReadOnlyList<Request>> GetPendingForAsync(int id)
        => (await GetPendingAsync().ConfigureAwait(false))
            .Where(x => x.Identifier == id.ToString() || x.Identifier.StartsWith(id + "#", StringComparison.Ordinal))
            .ToList();


    public static async Task<IReadOnlyList<Request>> GetDeliveredAsync()
    {
        var delivered = await UserNotifications.UNUserNotificationCenter.Current
            .GetDeliveredNotificationsAsync()
            .ConfigureAwait(false);

        return delivered.Select(x => ToRequest(x.Request)).ToList();
    }


    static Request ToRequest(UserNotifications.UNNotificationRequest native)
    {
        Calendar? calendar = null;
        Region? region = null;
        if (native.Trigger is UserNotifications.UNCalendarNotificationTrigger c)
        {
            var d = c.DateComponents;
            calendar = new Calendar(Value(d.Year), Value(d.Month), Value(d.Day), Value(d.Hour), Value(d.Minute), Value(d.Weekday), c.Repeats);
        }
#if IOS && !MACCATALYST
#pragma warning disable CA1416, CA1422
        else if (native.Trigger is UserNotifications.UNLocationNotificationTrigger { Region: CoreLocation.CLRegion r } l)
        {
            region = new Region(r.NotifyOnEntry, r.NotifyOnExit, l.Repeats);
        }
#pragma warning restore CA1416, CA1422
#endif
        return new Request(
            native.Identifier,
            (long)native.Content.InterruptionLevel,
            native.Content.Subtitle ?? String.Empty,
            calendar,
            region
        );
    }


    static int? Value(nint value) => value == Foundation.NSDateComponents.Undefined ? null : (int)value;

#elif ANDROID
    public record Active(
        int Id,
        string? Tag,
        string? ChannelId,
        int Progress,
        int ProgressMax,
        bool ProgressIndeterminate,
        bool ShowsChronometer,
        bool ChronometerCountDown,
        IReadOnlyList<string> TextLines,
        Android.App.NotificationVisibility Visibility,
        bool HasFullScreenIntent,
        bool OnlyAlertOnce
    );

    public record ChannelInfo(
        string NativeId,
        Android.App.NotificationImportance Importance,
        long[]? VibrationPattern,
        bool ShouldVibrate,
        string? Group,
        Android.Media.AudioUsageKind? AudioUsage,
        string? SoundUri
    );


    static Android.App.NotificationManager Manager
        => (Android.App.NotificationManager)Android.App.Application.Context.GetSystemService(Android.Content.Context.NotificationService)!;


    public static Active? GetActive(int id)
    {
        var sbn = (Manager.GetActiveNotifications() ?? []).FirstOrDefault(x => x.Id == id);
        if (sbn?.Notification == null)
            return null;

        var n = sbn.Notification;
        var extras = n.Extras;
        var lines = extras?.GetCharSequenceArray(Android.App.Notification.ExtraTextLines)?.Select(x => x.ToString()).ToList() ?? [];
        return new Active(
            sbn.Id,
            sbn.Tag,
            n.ChannelId,
            extras?.GetInt(Android.App.Notification.ExtraProgress) ?? 0,
            extras?.GetInt(Android.App.Notification.ExtraProgressMax) ?? 0,
            extras?.GetBoolean(Android.App.Notification.ExtraProgressIndeterminate) ?? false,
            extras?.GetBoolean(Android.App.Notification.ExtraShowChronometer) ?? false,
            extras?.GetBoolean(Android.App.Notification.ExtraChronometerCountDown) ?? false,
            lines,
            n.Visibility,
            n.FullScreenIntent != null,
            (n.Flags & Android.App.NotificationFlags.OnlyAlertOnce) != 0
        );
    }


    public static async Task<Active> WaitForActiveAsync(TestContext ctx, int id, Func<Active, bool>? until = null, TimeSpan? timeout = null)
    {
        Active? last = null;
        await ctx.WaitUntilAsync(
            () =>
            {
                last = GetActive(id);
                return last != null && (until?.Invoke(last) ?? true);
            },
            timeout ?? TimeSpan.FromSeconds(15),
            $"notification {id} to be active{(until == null ? "" : " with the expected state")} (last seen: {last})"
        ).ConfigureAwait(false);
        return last!;
    }


    public static ChannelInfo? GetChannel(string nativeId)
    {
        var c = Manager.GetNotificationChannel(nativeId);
        if (c == null)
            return null;

        return new ChannelInfo(
            c.Id!,
            c.Importance,
            c.GetVibrationPattern(),
            c.ShouldVibrate(),
            c.Group,
            c.AudioAttributes?.Usage,
            c.Sound?.ToString()
        );
    }


    public static IReadOnlyList<string> GetChannelIds()
        => (Manager.NotificationChannels ?? []).Select(x => x.Id!).ToList();


    public static IReadOnlyList<(string Id, string? Name)> GetGroups()
        => (Manager.NotificationChannelGroups ?? []).Select(x => (x.Id!, x.Name?.ToString())).ToList();
#endif
}
