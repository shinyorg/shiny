using System;
using Shiny.Extensions.Stores.Repositories;

namespace Shiny.Notifications;


/// <summary>
/// A delivered notification kept by the platforms that can't rebuild a Shiny <see cref="Notification"/> from what the OS
/// shows (Android, Windows) - so <see cref="INotificationManager.GetDeliveredNotifications"/>, OnDismissed and expiry
/// have the whole notification. Pruned against the OS's own list of shown notifications.
/// </summary>
public class StoredDelivery : IRepositoryEntity
{
    /// <summary>
    /// The notification id as a string (the repository key)
    /// </summary>
    public string Identifier { get; set; } = null!;

    /// <summary>
    /// The notification, serialized as its platform type (e.g. AndroidNotification) so nothing platform-specific is lost
    /// </summary>
    public string NotificationJson { get; set; } = null!;

    /// <summary>
    /// When it was shown
    /// </summary>
    public DateTimeOffset DeliveredAt { get; set; }
}
