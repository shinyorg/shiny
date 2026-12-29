using UserNotifications;

namespace Shiny.Notifications;


public record IosConfiguration(
    UNAuthorizationOptions UNAuthorizationOptions =
        UNAuthorizationOptions.Alert |
        UNAuthorizationOptions.Badge |
        UNAuthorizationOptions.Sound,

    UNNotificationPresentationOptions PresentationOptions =
        UNNotificationPresentationOptions.Banner |
        UNNotificationPresentationOptions.Badge |
        UNNotificationPresentationOptions.Sound 
)
{
    /// <summary>
    /// How many occurrences are scheduled ahead for a repeat the OS can't repeat itself (a trigger with
    /// <see cref="IntervalTrigger.EndAt"/>, or an interval anchored at <see cref="IntervalTrigger.StartAt"/>). More are
    /// scheduled whenever the app is active. iOS keeps at most 64 pending requests across the app.
    /// </summary>
    public int MaxExpandedOccurrences { get; init; } = 16;
}
