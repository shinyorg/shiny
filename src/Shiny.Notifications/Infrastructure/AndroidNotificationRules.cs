namespace Shiny.Notifications;


/// <summary>The AlarmManager mode asked for - mirrors <c>AndroidAlarmMode</c>, which only exists in the Android build.</summary>
enum AlarmModeRequest
{
    Auto,
    Inexact,
    InexactAllowWhileIdle,
    Exact,
    ExactAllowWhileIdle,
    AlarmClock
}


/// <summary>The AlarmManager call a scheduled notification is set with.</summary>
enum AlarmCall
{
    Set,
    SetAndAllowWhileIdle,
    SetExact,
    SetExactAndAllowWhileIdle,
    SetAlarmClock
}


/// <summary>The notification style used - only one applies.</summary>
enum AndroidStyleChoice
{
    Conversation,
    BigPicture,
    Inbox,
    BigText,
    None
}


/// <summary>
/// The decisions the Android notification manager makes, kept off the Android APIs so they are unit tested.
/// </summary>
static class AndroidNotificationRules
{
    /// <summary>
    /// The AlarmManager call for a mode. Without exact alarm access (Android 12+) the exact calls throw, so every
    /// exact mode falls back to an inexact alarm that may fire while idle - delivered late rather than never.
    /// </summary>
    internal static AlarmCall GetAlarmCall(AlarmModeRequest mode, bool canScheduleExact) => mode switch
    {
        AlarmModeRequest.Inexact => AlarmCall.Set,
        AlarmModeRequest.InexactAllowWhileIdle => AlarmCall.SetAndAllowWhileIdle,
        AlarmModeRequest.Exact => canScheduleExact ? AlarmCall.SetExact : AlarmCall.SetAndAllowWhileIdle,
        AlarmModeRequest.ExactAllowWhileIdle => canScheduleExact ? AlarmCall.SetExactAndAllowWhileIdle : AlarmCall.SetAndAllowWhileIdle,
        AlarmModeRequest.AlarmClock => canScheduleExact ? AlarmCall.SetAlarmClock : AlarmCall.SetAndAllowWhileIdle,
        _ => canScheduleExact ? AlarmCall.SetExactAndAllowWhileIdle : AlarmCall.SetAndAllowWhileIdle
    };


    /// <summary>True when an exact mode had to fall back because exact alarm access isn't granted.</summary>
    internal static bool IsExactFallback(AlarmModeRequest mode, bool canScheduleExact)
        => !canScheduleExact && mode is AlarmModeRequest.Exact or AlarmModeRequest.ExactAllowWhileIdle or AlarmModeRequest.AlarmClock;


    /// <summary>
    /// A conversation (Sender) wins over an image, which wins over InboxLines, which wins over UseBigTextStyle.
    /// </summary>
    internal static AndroidStyleChoice GetStyle(bool hasSender, bool hasImage, bool hasInboxLines, bool useBigText)
    {
        if (hasSender)
            return AndroidStyleChoice.Conversation;

        if (hasImage)
            return AndroidStyleChoice.BigPicture;

        if (hasInboxLines)
            return AndroidStyleChoice.Inbox;

        return useBigText ? AndroidStyleChoice.BigText : AndroidStyleChoice.None;
    }


    /// <summary>
    /// The channel owns the sound, so silencing is the only per-notification control - and with no sound there is no
    /// heads-up either, so a notification without a banner is silenced too.
    /// </summary>
    internal static bool IsSilent(NotificationPresentation presentation)
        => !presentation.HasFlag(NotificationPresentation.Sound) || !presentation.HasFlag(NotificationPresentation.Banner);


    internal static bool ShowsBadge(NotificationPresentation presentation)
        => presentation.HasFlag(NotificationPresentation.Badge);
}
