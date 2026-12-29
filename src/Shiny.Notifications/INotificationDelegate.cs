using System.Threading.Tasks;

namespace Shiny.Notifications;


/// <summary>
/// Application-supplied delegate that receives notification callbacks. Register an implementation with the Shiny host.
/// Every member but <see cref="OnEntry"/> has a default, so implement only what the app needs.
/// </summary>
public interface INotificationDelegate
{
    /// <summary>
    /// Invoked when the user taps a notification or responds via an action (including text reply input).
    /// </summary>
    /// <param name="response">The interaction response containing the originating notification, the action identifier, and any reply text.</param>
    Task OnEntry(NotificationResponse response);


    /// <summary>
    /// Invoked when a notification is delivered - sent with no trigger, a scheduled or repeating alarm firing, or a
    /// geofence trigger. Android: always, also with the app in the background (inside a broadcast receiver, so keep it
    /// short). iOS/macOS: only while the app is running - the OS shows background deliveries without telling the app.
    /// Windows: immediate sends only. Runs even when <see cref="OnPresenting"/> hid the notification.
    /// </summary>
    Task OnReceived(Notification notification) => Task.CompletedTask;


    /// <summary>
    /// Invoked when the user swipes the notification away or clears all. Never routed to <see cref="OnEntry"/>.
    /// Android: always. iOS/macOS: through the category's custom dismiss action, which Shiny sets on every channel.
    /// Windows: while the app is running. Linux: when the daemon reports it dismissed by the user.
    /// </summary>
    Task OnDismissed(Notification notification) => Task.CompletedTask;


    /// <summary>
    /// Decides how a notification is presented, just before it is shown. Return <see cref="NotificationPresentation.Hidden"/>
    /// to skip showing it. Android: every notification. iOS/macOS: only while the app is in the foreground (the OS
    /// presents background ones itself). Windows and Linux: immediate and in-process scheduled notifications.
    /// </summary>
    /// <param name="notification">The notification about to be shown.</param>
    /// <param name="proposed">The notification's <see cref="Notification.Presentation"/>, or the platform default.</param>
    ValueTask<NotificationPresentation> OnPresenting(Notification notification, NotificationPresentation proposed)
        => ValueTask.FromResult(proposed);


    /// <summary>
    /// Invoked when notification access changes outside the app - the user blocked or allowed its notifications (or,
    /// on Android, a channel). Android: from the system broadcast and on app foreground. iOS/macOS/Windows: checked when
    /// the app comes to the foreground. Not raised on Linux.
    /// </summary>
    Task OnAccessChanged(AccessState state) => Task.CompletedTask;
}
