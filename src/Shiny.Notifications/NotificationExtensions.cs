using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Shiny.Notifications;


public static class NotificationExtensions
{
    internal static TNotification TryToNative<TNotification>(this Notification notification) where TNotification: Notification, new()
    {
        if (notification is TNotification native)
            return native;

        return new TNotification
        {
            Id = notification.Id,
            BadgeCount = notification.BadgeCount,
            Channel = notification.Channel,
            ScheduleDate = notification.ScheduleDate,
            Thread = notification.Thread,
            RepeatInterval = notification.RepeatInterval,
            Title = notification.Title,
            Message = notification.Message,
            Subtitle = notification.Subtitle,
            ImageData = notification.ImageData,
            Silent = notification.Silent,
            Sound = notification.Sound,
            Presentation = notification.Presentation,
            ExpiresAfter = notification.ExpiresAfter,
            Geofence = notification.Geofence,
            Payload = notification.Payload,
            ImageUri = notification.ImageUri,
            Sender = notification.Sender,
            ConversationId = notification.ConversationId,
            ConversationTitle = notification.ConversationTitle,
            Recipients = notification.Recipients
        };
    }
    
    public static async Task<AccessState> RequestRequiredAccess(this INotificationManager notificationManager, Notification notification)
    {
        var request = AccessRequestFlags.Notification;
        if (notification.RepeatInterval != null)
            request |= AccessRequestFlags.TimeSensitivity;

        if (notification.ScheduleDate != null || notification.RepeatInterval != null)
            request |= AccessRequestFlags.TimeSensitivity;

        if (notification.Geofence != null)
            request |= AccessRequestFlags.LocationAware;

        var result = await notificationManager
            .RequestAccess(request)
            .ConfigureAwait(false);

        return result;
    }


    public static void AssertValid(this Notification notification)
    {
        var triggers = 0;
        triggers += notification.ScheduleDate == null ? 0 : 1;
        triggers += notification.Geofence == null ? 0 : 1;
        triggers += notification.RepeatInterval == null ? 0 : 1;

        if (triggers > 1)
            throw new InvalidOperationException("You cannot mix scheduled date, repeated interval, and/or geofences on a notification");

        if (triggers > 0 && notification.BadgeCount > 0)
            throw new InvalidOperationException("BadgeCount is not respected for triggered notifications");

        if (notification.Message.IsEmpty())
            throw new InvalidOperationException("You must have a message on your notification");

        if (notification.BadgeCount < 0)
            throw new InvalidOperationException("BadgeCount must be >= 0");

        if (notification.ScheduleDate != null && notification.ScheduleDate < DateTimeOffset.UtcNow)
            throw new InvalidOperationException("ScheduleDate must be set in the future");

        if (notification.ExpiresAfter != null && notification.ExpiresAfter <= TimeSpan.Zero)
            throw new InvalidOperationException("ExpiresAfter must be greater than zero");

        notification.RepeatInterval?.AssertValid();
        notification.Geofence?.AssertValid();
        notification.AssertValidConversation();
    }


    internal static void AssertValidConversation(this Notification notification)
    {
        if (notification.Sender == null)
        {
            if (!notification.ConversationId.IsEmpty() || !notification.ConversationTitle.IsEmpty() || notification.Recipients?.Count > 0)
                throw new InvalidOperationException("ConversationId, ConversationTitle and Recipients require a Sender");

            return;
        }

        AssertValidPerson(notification.Sender, nameof(Notification.Sender));
        if (notification.Recipients != null)
        {
            foreach (var recipient in notification.Recipients)
                AssertValidPerson(recipient, nameof(Notification.Recipients));
        }
    }


    static void AssertValidPerson(NotificationPerson? person, string property)
    {
        if (person == null)
            throw new InvalidOperationException($"{property} cannot contain a null person");

        if (person.Id.IsEmpty())
            throw new InvalidOperationException($"{property} must have an Id");

        if (person.DisplayName.IsEmpty())
            throw new InvalidOperationException($"{property} must have a DisplayName");
    }


    /// <summary>
    /// The conversation a communication notification belongs to - <see cref="Notification.ConversationId"/>, otherwise
    /// the sender's id (a one-to-one conversation). Null when the notification has no <see cref="Notification.Sender"/>.
    /// </summary>
    public static string? GetConversationId(this Notification notification)
    {
        if (notification.Sender == null)
            return null;

        return notification.ConversationId.IsEmpty() ? notification.Sender.Id : notification.ConversationId;
    }


    /// <summary>
    /// True when the notification should show as a group conversation - it has a
    /// <see cref="Notification.ConversationTitle"/> or more than one recipient.
    /// </summary>
    public static bool IsGroupConversation(this Notification notification)
        => notification.Sender != null &&
           (!notification.ConversationTitle.IsEmpty() || notification.Recipients?.Count > 1);


    /// <summary>
    /// Cancels each of the notifications within <paramref name="scope"/>.
    /// </summary>
    public static async Task Cancel(this INotificationManager notifications, IEnumerable<int> ids, CancelScope scope = CancelScope.All)
    {
        foreach (var id in ids.Distinct().ToList())
            await notifications.Cancel(id, scope).ConfigureAwait(false);
    }


    /// <summary>
    /// Cancels, within <paramref name="scope"/>, every pending and/or delivered notification that matches
    /// <paramref name="predicate"/>. Returns how many distinct notifications were cancelled.
    /// </summary>
    public static async Task<int> Cancel(this INotificationManager notifications, Func<Notification, bool> predicate, CancelScope scope = CancelScope.All)
    {
        var candidates = new List<Notification>();
        if (scope != CancelScope.DisplayedOnly)
            candidates.AddRange(await notifications.GetPendingNotifications().ConfigureAwait(false));

        if (scope != CancelScope.Pending)
        {
            var delivered = await notifications.GetDeliveredNotifications().ConfigureAwait(false);
            candidates.AddRange(delivered.Select(x => x.Notification));
        }

        var ids = candidates
            .Where(predicate)
            .Select(x => x.Id)
            .Distinct()
            .ToList();

        await notifications.Cancel(ids, scope).ConfigureAwait(false);
        return ids.Count;
    }


    /// <summary>
    /// True when the notification carries an image - <see cref="Notification.ImageUri"/> or <see cref="Notification.ImageData"/>
    /// </summary>
    public static bool HasImage(this Notification notification)
        => !notification.ImageUri.IsEmpty() || notification.ImageData is { Length: > 0 };


    /// <summary>
    /// The presentation proposed to <see cref="INotificationDelegate.OnPresenting"/> - the notification's own
    /// <see cref="Notification.Presentation"/>, List | Badge when it is <see cref="Notification.Silent"/>, else the
    /// platform default.
    /// </summary>
    internal static NotificationPresentation GetProposedPresentation(this Notification notification, NotificationPresentation platformDefault)
    {
        if (notification.Presentation != null)
            return notification.Presentation.Value;

        return notification.Silent
            ? NotificationPresentation.List | NotificationPresentation.Badge
            : platformDefault;
    }


    /// <summary>
    /// Runs every delegate's <see cref="INotificationDelegate.OnPresenting"/> in turn, each given the previous one's
    /// answer. A delegate that throws is logged and leaves the presentation as it was.
    /// </summary>
    internal static async Task<NotificationPresentation> ResolvePresentation(
        this IEnumerable<INotificationDelegate> delegates,
        Notification notification,
        NotificationPresentation proposed,
        Microsoft.Extensions.Logging.ILogger logger
    )
    {
        var result = proposed;
        foreach (var d in delegates)
        {
            try
            {
                result = await d.OnPresenting(notification, result).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Microsoft.Extensions.Logging.LoggerExtensions.LogError(logger, ex, "OnPresenting failed for notification {NotificationId}", notification.Id);
            }
        }
        return result;
    }


    /// <summary>
    /// The occurrences to schedule one by one for a repeating notification the platform can't repeat natively - see
    /// <see cref="IntervalTrigger.StartAt"/> and <see cref="IntervalTrigger.EndAt"/>.
    /// </summary>
    internal static IReadOnlyList<DateTimeOffset> GetExpandedOccurrences(this IntervalTrigger trigger, int max)
        => trigger.GetOccurrences(trigger.TimeProvider.GetUtcNow(), max);


    public static Task Send(this INotificationManager notifications, string title, string message, string? channel = null, DateTime? scheduleDate = null)
        => notifications.Send(new Notification
        {
            Title = title,
            Message = message,
            Channel = channel,
            ScheduleDate = scheduleDate
        });
}
