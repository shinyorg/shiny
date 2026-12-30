using System.Collections.Concurrent;
using Shiny.Notifications;

namespace Shiny.DeviceTests.Tests;


// OnEntry and OnDismissed only fire when a person taps or swipes a notification - the suites can't, but anything
// that does lands here. OnReceived / OnPresenting fire for notifications delivered while the app is in the foreground.
public class TestNotificationDelegate(EventHub events) : INotificationDelegate
{
    public const string EntryTopic = "notifications.entry";
    public const string ReceivedTopic = "notifications.received";
    public const string PresentingTopic = "notifications.presenting";
    public const string AccessChangedTopic = "notifications.accesschanged";

    /// <summary>Ids OnPresenting answers Hidden for - a test adds one before sending and removes it afterwards.</summary>
    public static readonly ConcurrentDictionary<int, byte> HideIds = new();


    public Task OnEntry(NotificationResponse response)
    {
        events.Publish(EntryTopic, response);
        return Task.CompletedTask;
    }


    public Task OnReceived(Notification notification)
    {
        events.Publish(ReceivedTopic, notification);
        return Task.CompletedTask;
    }


    public ValueTask<NotificationPresentation> OnPresenting(Notification notification, NotificationPresentation proposed)
    {
        events.Publish(PresentingTopic, new PresentingCall(notification, proposed));
        return ValueTask.FromResult(HideIds.ContainsKey(notification.Id) ? NotificationPresentation.Hidden : proposed);
    }


    public Task OnAccessChanged(AccessState state)
    {
        events.Publish(AccessChangedTopic, state);
        return Task.CompletedTask;
    }
}


public record PresentingCall(Notification Notification, NotificationPresentation Proposed);
