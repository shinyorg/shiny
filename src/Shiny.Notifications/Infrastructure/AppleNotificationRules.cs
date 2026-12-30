using System;
using System.Collections.Generic;
using System.Linq;

namespace Shiny.Notifications;


/// <summary>
/// <c>UNNotificationInterruptionLevel</c> with Apple's raw values. The binding's original members (Active, Critical,
/// Passive, TimeSensitive) carry the wrong values - mapping through them delivered Critical channels as Active - so the
/// platforms cast from this instead.
/// </summary>
enum AppleInterruptionLevel : long
{
    Passive = 0,
    Active = 1,
    TimeSensitive = 2,
    Critical = 3
}


/// <summary>What a repeat sent one occurrence at a time needs next.</summary>
/// <param name="Add">Occurrences to schedule now.</param>
/// <param name="Finished">Nothing is pending and nothing is left - the repeat is done and its record can go.</param>
record OccurrenceTopUp(IReadOnlyList<DateTimeOffset> Add, bool Finished);


/// <summary>
/// The decisions the iOS / Mac Catalyst (Platforms/Apple) and macOS (Platforms/MacOS) notification managers share,
/// kept off UserNotifications so both copies use the same rules and they are unit tested.
/// </summary>
static class AppleNotificationRules
{
    /// <summary>iOS keeps at most 64 pending requests per app.</summary>
    internal const int MaxPendingRequests = 64;

    /// <summary>A response within this long of the app first becoming active is the one that launched it.</summary>
    internal static readonly TimeSpan LaunchWindow = TimeSpan.FromSeconds(5);

    internal const char OccurrenceSeparator = '#';


    /// <summary>
    /// The interruption level for a notification with no explicit <c>AppleNotification.InterruptionLevel</c>: the
    /// channel's importance, or passive (quietly to the list) when the notification won't show a banner.
    /// </summary>
    internal static AppleInterruptionLevel GetInterruptionLevel(ChannelImportance importance, NotificationPresentation presentation)
    {
        if (!presentation.HasFlag(NotificationPresentation.Banner))
            return AppleInterruptionLevel.Passive;

        return importance switch
        {
            ChannelImportance.Low => AppleInterruptionLevel.Passive,
            ChannelImportance.High => AppleInterruptionLevel.TimeSensitive,
            ChannelImportance.Critical => AppleInterruptionLevel.Critical,
            _ => AppleInterruptionLevel.Active
        };
    }


    /// <summary>
    /// A repeat the OS can't repeat itself - it has an EndAt, an anchored interval, or a StartAt still ahead - is
    /// scheduled one occurrence at a time.
    /// </summary>
    internal static bool IsScheduledByOccurrence(IntervalTrigger trigger, DateTimeOffset now)
        => !trigger.IsOpenEnded || (trigger.StartAt != null && trigger.StartAt > now);


    /// <summary>
    /// The occurrences to add so <paramref name="maxOccurrences"/> are pending, continuing after the last one already
    /// scheduled (<paramref name="scheduled"/>, from the pending request identifiers).
    /// </summary>
    internal static OccurrenceTopUp PlanTopUp(IntervalTrigger trigger, IReadOnlyCollection<DateTimeOffset> scheduled, DateTimeOffset now, int maxOccurrences)
    {
        var last = scheduled.Count == 0 ? (DateTimeOffset?)null : scheduled.Max();
        var after = last != null && last > now ? last.Value : now;
        var needed = Math.Max(1, maxOccurrences) - scheduled.Count;
        IReadOnlyList<DateTimeOffset> add = needed > 0
            ? trigger.GetOccurrences(after, needed)
            : [];

        return new OccurrenceTopUp(add, scheduled.Count == 0 && add.Count == 0);
    }


    /// <summary>
    /// How many of <paramref name="wanted"/> occurrences fit under the 64 pending request limit - always at least one
    /// for a notification with nothing pending yet, so a full queue doesn't drop it altogether.
    /// </summary>
    internal static int GetScheduleCount(int wanted, int pendingTotal, int pendingForThisNotification, int maxPending = MaxPendingRequests)
    {
        var room = maxPending - pendingTotal;
        return Math.Max(0, Math.Min(wanted, Math.Max(room, pendingForThisNotification == 0 ? 1 : 0)));
    }


    /// <summary>
    /// iOS doesn't say which response launched the app, so the first one within <see cref="LaunchWindow"/> of first
    /// becoming active - and before the app was ever backgrounded - counts.
    /// </summary>
    internal static bool IsLaunchResponse(bool wasBackgrounded, DateTimeOffset? firstActiveAt, DateTimeOffset now)
    {
        if (wasBackgrounded)
            return false;

        return firstActiveAt == null || now - firstActiveAt.Value < LaunchWindow;
    }


    /// <summary>OnAccessChanged fires for a change from a known state - never for the first state the app sees.</summary>
    internal static bool ShouldRaiseAccessChanged(bool known, int previous, int current)
        => known && previous != current;


    /// <summary>
    /// The notification id of a request identifier - "&lt;id&gt;", or "&lt;id&gt;#&lt;occurrence&gt;" for an occurrence
    /// scheduled on its own. False for a request Shiny didn't name (id is then 0).
    /// </summary>
    internal static bool TryParseIdentifier(string? identifier, out int id, out long? occurrence)
    {
        id = 0;
        occurrence = null;
        if (String.IsNullOrEmpty(identifier))
            return false;

        var index = identifier.IndexOf(OccurrenceSeparator);
        if (index < 0)
            return Int32.TryParse(identifier, out id);

        if (!Int32.TryParse(identifier.AsSpan(0, index), out id))
            return false;

        if (Int64.TryParse(identifier.AsSpan(index + 1), out var o))
            occurrence = o;

        return true;
    }


    /// <summary>True when <paramref name="identifier"/> is notification <paramref name="id"/> or one of its occurrences.</summary>
    internal static bool IsFor(string? identifier, int id)
        => TryParseIdentifier(identifier, out var parsed, out _) && parsed == id;


    internal static bool IsOccurrence(string identifier)
        => identifier.IndexOf(OccurrenceSeparator) >= 0;


    internal static string GetOccurrenceIdentifier(int id, DateTimeOffset at)
        => $"{id}{OccurrenceSeparator}{at.ToUnixTimeSeconds()}";


    internal static DateTimeOffset? GetOccurrenceTime(string identifier)
    {
        TryParseIdentifier(identifier, out _, out var occurrence);
        return occurrence == null ? null : DateTimeOffset.FromUnixTimeSeconds(occurrence.Value);
    }
}
