using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Shiny.Notifications;


/// <summary>
/// A notification on screen, as the group summary sees it
/// </summary>
/// <param name="Id">The notification id.</param>
/// <param name="Group">Its group (<see cref="Notification.Thread"/>).</param>
/// <param name="Title">Its title.</param>
/// <param name="Message">Its text.</param>
/// <param name="PostTime">When it was posted (any monotonic unit - only the order matters).</param>
/// <param name="ChannelId">The channel it was posted to.</param>
record GroupedNotification(int Id, string? Group, string? Title, string? Message, long PostTime, string? ChannelId);


/// <summary>
/// What to do with a group's summary notification
/// </summary>
enum GroupSummaryAction
{
    /// <summary>Nothing - no summary is showing and the group has fewer than two notifications.</summary>
    None,
    /// <summary>Post the summary, or update the one showing.</summary>
    Post,
    /// <summary>Remove the summary - the group is empty.</summary>
    Cancel
}


/// <summary>
/// The summary to post for a group
/// </summary>
/// <param name="Action">Post, cancel or leave the summary.</param>
/// <param name="Count">How many notifications are in the group.</param>
/// <param name="Lines">The inbox lines, newest first.</param>
/// <param name="ChannelId">The channel of the newest notification in the group - the summary is posted to it.</param>
record GroupSummaryPlan(GroupSummaryAction Action, int Count, IReadOnlyList<string> Lines, string? ChannelId);


/// <summary>
/// Decides when Android needs a group summary notification. Without one, notifications sharing a group
/// (<see cref="Notification.Thread"/>) are not bundled consistently. Android posts and reads notifications
/// asynchronously, so the notification just posted (or cancelled) is passed in rather than trusted to be in the active list.
/// </summary>
static class NotificationGroupSummary
{
    /// <summary>
    /// The tag Shiny posts summaries under - (tag, id) pairs are unique, so a summary id can never collide with a
    /// notification's own id
    /// </summary>
    public const string Tag = "shiny.notifications.group-summary";


    /// <summary>
    /// A stable id for a group's summary. String.GetHashCode is randomized per process, so a summary posted before a
    /// restart could not be found again with it.
    /// </summary>
    public static int GetSummaryId(string group)
    {
        // FNV-1a
        unchecked
        {
            var hash = (int)2166136261;
            foreach (var c in group)
            {
                hash ^= c;
                hash *= 16777619;
            }
            return hash;
        }
    }


    /// <summary>
    /// Works out the summary for <paramref name="group"/>.
    /// </summary>
    /// <param name="active">The app's notifications on screen (summaries excluded).</param>
    /// <param name="group">The group to summarize.</param>
    /// <param name="summaryShowing">Whether the group's summary is already on screen.</param>
    /// <param name="posted">A notification just posted, which the active list may not show yet.</param>
    /// <param name="removedId">A notification just cancelled, which the active list may still show.</param>
    /// <param name="maxLines">The most inbox lines to show.</param>
    public static GroupSummaryPlan Plan(
        IEnumerable<GroupedNotification> active,
        string group,
        bool summaryShowing,
        GroupedNotification? posted,
        int? removedId,
        int maxLines
    )
    {
        var members = active
            .Where(x => x.Group == group && x.Id != removedId && x.Id != posted?.Id)
            .ToList();

        if (posted != null && posted.Group == group && posted.Id != removedId)
            members.Add(posted);

        var newestFirst = members
            .OrderByDescending(x => x.PostTime)
            .ToList();

        var lines = newestFirst
            .Select(x => FormatLine(x.Title, x.Message))
            .Where(x => !String.IsNullOrWhiteSpace(x))
            .Take(Math.Max(0, maxLines))
            .ToList();

        var action = members.Count switch
        {
            0 => summaryShowing ? GroupSummaryAction.Cancel : GroupSummaryAction.None,
            // cancelling a summary also removes its children on Android, so one left keeps the summary showing
            1 => summaryShowing ? GroupSummaryAction.Post : GroupSummaryAction.None,
            _ => GroupSummaryAction.Post
        };

        return new GroupSummaryPlan(action, members.Count, lines, newestFirst.FirstOrDefault()?.ChannelId);
    }


    /// <summary>
    /// "Title: message", or whichever of the two is set
    /// </summary>
    public static string FormatLine(string? title, string? message)
    {
        var hasTitle = !String.IsNullOrWhiteSpace(title);
        var hasMessage = !String.IsNullOrWhiteSpace(message);

        if (hasTitle && hasMessage)
            return title!.Trim() + ": " + message!.Trim();

        if (hasTitle)
            return title!.Trim();

        return hasMessage ? message!.Trim() : String.Empty;
    }


    /// <summary>
    /// Formats the summary title, e.g. "{0} new notifications". A format the count can't be put into is shown as written.
    /// </summary>
    public static string FormatSummaryText(string? format, int count)
    {
        if (String.IsNullOrWhiteSpace(format))
            return count.ToString(CultureInfo.CurrentCulture);

        try
        {
            return String.Format(CultureInfo.CurrentCulture, format, count);
        }
        catch (FormatException)
        {
            return format;
        }
    }
}
