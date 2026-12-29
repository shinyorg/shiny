using System;
using System.Collections.Generic;
using Shiny.Extensions.Stores.Repositories;

namespace Shiny.Notifications;


/// <summary>
/// Describes a local notification, including its content, target channel, optional payload, and optional trigger (scheduled, repeating, or geofence).
/// </summary>
public class Notification : IRepositoryEntity
{
    /// <summary>
    /// The notification identifier. If left as 0 the library will assign one automatically when the notification is sent.
    /// </summary>
    public int Id { get; set; }

    /// <summary>
    /// The title of the notification.
    /// </summary>
    public string? Title { get; set; }

    /// <summary>
    /// The body text of the notification.
    /// </summary>
    public string? Message { get; set; }

    /// <summary>
    /// A secondary line - iOS/macOS subtitle, Android sub-text, the second text line of a Windows toast; Linux appends
    /// it to the body.
    /// </summary>
    public string? Subtitle { get; set; }

    /// <summary>
    /// The identifier of the channel this notification belongs to.
    /// </summary>
    public string? Channel { get; set; }

    /// <summary>
    /// Custom key/value data delivered with the notification and returned in the entry response.
    /// </summary>
    public IDictionary<string, string> Payload { get; set; } = new Dictionary<string, string>(0);

    /// <summary>
    /// An image shown with the notification - an http(s) URL, a file:// URI, a local file path, or "resource://&lt;name&gt;"
    /// for an app resource (Android drawable, Apple bundle or asset catalog image, Windows ms-appx file). It is downloaded
    /// (or copied) when the notification is sent, so a scheduled notification shows the image as it was then. If it
    /// can't be read the notification is still sent, without it. iOS/macOS attach it (JPEG, PNG, GIF, HEIC; up to 10 MB),
    /// Android shows it as a big picture, Windows as the toast's hero image.
    /// </summary>
    public string? ImageUri { get; set; }

    /// <summary>
    /// The image as bytes (JPEG, PNG, GIF, HEIC), used when <see cref="ImageUri"/> is not set. Written to the cache when
    /// the notification is sent and shown exactly like <see cref="ImageUri"/>. Not persisted with a scheduled
    /// notification - the stored file is.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public byte[]? ImageData { get; set; }

    /// <summary>
    /// Shows the notification in the list without a sound, vibration or banner. Shorthand for a
    /// <see cref="Presentation"/> of List | Badge; when <see cref="Presentation"/> is set it wins.
    /// </summary>
    public bool Silent { get; set; }

    /// <summary>
    /// A sound for this notification only, overriding its channel's. iOS/macOS: a sound file in the app bundle or
    /// Library/Sounds. Windows: an ms-appx:/// or ms-winsoundevent: source. Linux: a sound file path. Android ignores it
    /// (logged) - since Android 8 the channel owns the sound, so use a channel per sound.
    /// </summary>
    public string? Sound { get; set; }

    /// <summary>
    /// How the notification is presented, passed to <see cref="INotificationDelegate.OnPresenting"/> as its proposal. Null
    /// uses the platform default (on iOS/macOS the configured PresentationOptions).
    /// </summary>
    public NotificationPresentation? Presentation { get; set; }

    /// <summary>
    /// Removes the notification from the list this long after it is shown. Android: SetTimeoutAfter. Windows: the
    /// toast's ExpirationTime. Linux: the expire timeout. iOS/macOS have no expiring notification, so it is removed the
    /// next time the app is active after it has expired.
    /// </summary>
    public TimeSpan? ExpiresAfter { get; set; }

    /// <summary>
    /// The value to display on the app icon badge; set to 0 to clear. Android auto-increments by default and this value overrides that. iOS/UWP only show a badge when this is set.
    /// </summary>
    public int? BadgeCount { get; set; }

    /// <summary>
    /// Grouping identifier used to bundle related notifications (iOS thread identifier, Android group key).
    /// </summary>
    public string? Thread { get; set; }

    /// <summary>
    /// Schedules the notification to fire at a specific date and time. Cannot be combined with RepeatInterval or Geofence.
    /// </summary>
    public DateTimeOffset? ScheduleDate { get; set; }

    /// <summary>
    /// Triggers the notification when the device enters or exits a geofenced region. Cannot be combined with ScheduleDate or RepeatInterval.
    /// </summary>
    public GeofenceTrigger? Geofence { get; set; }

    /// <summary>
    /// Triggers the notification on a recurring interval or time-of-day. Cannot be combined with ScheduleDate or Geofence.
    /// </summary>
    public IntervalTrigger? RepeatInterval { get; set; }

    /// <summary>
    /// Makes this a communication (messaging) notification from this person. iOS/Mac Catalyst/macOS: an
    /// INSendMessageIntent is donated and the notification shows the sender's avatar and can break through Focus for
    /// allowed people - the app needs the communication notifications entitlement and NSUserActivityTypes
    /// (<c>&lt;ShinyNotificationsCommunication&gt;true&lt;/ShinyNotificationsCommunication&gt;</c>). Android: a
    /// MessagingStyle notification with a long-lived conversation shortcut, so it lands in the Conversations section.
    /// <see cref="Notification.Message"/> is the message text. Ignored on Windows and Linux.
    /// </summary>
    public NotificationPerson? Sender { get; set; }

    /// <summary>
    /// Identifies the conversation the message belongs to - iOS conversationIdentifier, Android conversation shortcut id.
    /// Defaults to the <see cref="Sender"/>'s Id (a one-to-one conversation). Requires <see cref="Sender"/>.
    /// </summary>
    public string? ConversationId { get; set; }

    /// <summary>
    /// The name of a group conversation (iOS speakableGroupName, Android MessagingStyle conversation title). Setting it,
    /// or more than one <see cref="Recipients"/>, shows the notification as a group conversation. Requires <see cref="Sender"/>.
    /// </summary>
    public string? ConversationTitle { get; set; }

    /// <summary>
    /// The other people in a group conversation. Requires <see cref="Sender"/>.
    /// </summary>
    public IReadOnlyList<NotificationPerson>? Recipients { get; set; }


    /// <summary>
    /// The repository identifier for this notification (the string form of <see cref="Id"/>).
    /// </summary>
    public string Identifier => this.Id.ToString();
}
