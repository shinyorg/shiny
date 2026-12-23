using System;
using System.Diagnostics.CodeAnalysis;
using Android.Content;

namespace Shiny.Notifications;


/// <summary>
/// Android notification options - pass to <c>AddNotifications(new AndroidConfiguration { ... })</c>.
/// </summary>
public record AndroidConfiguration
{
    /// <summary>
    /// The intent flags of the activity a notification tap opens, for every <see cref="AndroidNotification"/> that
    /// doesn't set its own <see cref="AndroidNotification.LaunchActivityFlags"/>. The default starts a fresh task;
    /// <c>NewTask | ClearTop | SingleTop</c> (with a <c>LaunchMode.SingleTop</c> activity) resumes the running one
    /// instead. Default: <c>NewTask | ClearTask</c>.
    /// </summary>
    public ActivityFlags LaunchActivityFlags { get; init; } = ActivityFlags.NewTask | ActivityFlags.ClearTask;

    /// <summary>
    /// The activity a notification tap opens, for every <see cref="AndroidNotification"/> that doesn't set its own
    /// <see cref="AndroidNotification.LaunchActivityType"/>. Default: null - the package's launcher activity.
    /// </summary>
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
    public Type? LaunchActivityType { get; init; }

    /// <summary>
    /// Posts a group summary notification once two or more notifications on screen share a
    /// <see cref="Notification.Thread"/>, keeps it up to date as they come and go, and removes it with the last one.
    /// Android only bundles a group consistently when it has a summary. Default: true.
    /// </summary>
    public bool AutoGroupSummary { get; init; } = true;

    /// <summary>
    /// The title of a group summary, formatted with the number of notifications in the group as {0} - set it from your
    /// resources to localize it. Default: "{0} new notifications".
    /// </summary>
    public string GroupSummaryTextFormat { get; init; } = "{0} new notifications";

    /// <summary>
    /// The most notifications listed (newest first, as InboxStyle lines) in a group summary. Default: 5.
    /// </summary>
    public int GroupSummaryMaxLines { get; init; } = 5;

    /// <summary>
    /// The name a communication notification's MessagingStyle gives the device's user - it shows next to replies the
    /// user sends from the notification. Set it from your resources to localize it. Default: "You".
    /// </summary>
    public string MessagingUserDisplayName { get; init; } = "You";

    /// <summary>
    /// When the user replies to a communication notification (<see cref="Notification.Sender"/>) through a
    /// <see cref="ChannelActionType.TextReply"/> action, the reply is added to the conversation and the notification
    /// stays on screen, instead of being removed once <see cref="INotificationDelegate.OnEntry"/> has run. Default: true.
    /// </summary>
    public bool AppendRepliesToConversation { get; init; } = true;
}
