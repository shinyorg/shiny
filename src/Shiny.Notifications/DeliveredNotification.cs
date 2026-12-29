using System;

namespace Shiny.Notifications;


/// <summary>
/// A notification currently shown in the notification list.
/// </summary>
/// <param name="Notification">The notification - only Id, Title, Message and Channel when another library posted it.</param>
/// <param name="DeliveredAt">When it was shown.</param>
public record DeliveredNotification(Notification Notification, DateTimeOffset DeliveredAt);
