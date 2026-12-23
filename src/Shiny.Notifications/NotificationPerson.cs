namespace Shiny.Notifications;


/// <summary>
/// A person in a conversation - the <see cref="Notification.Sender"/> of a communication notification, or one of its
/// <see cref="Notification.Recipients"/>.
/// </summary>
/// <param name="Id">
/// Your stable identifier for the person (a user id). iOS uses it as the INPerson custom identifier (and as the handle
/// when <paramref name="Handle"/> is not set); Android uses it as the Person key.
/// </param>
/// <param name="DisplayName">The name shown with the message.</param>
/// <param name="AvatarUri">
/// The person's picture - an http(s) URL, a file:// URI or a local file path, read the same way as
/// <see cref="Notification.ImageUri"/> (downloaded or copied when the notification is sent; a picture that can't be read
/// is left out, never the notification). Only the <see cref="Notification.Sender"/>'s avatar is shown.
/// </param>
/// <param name="Handle">
/// An address the system can match against the user's contacts (and Focus / Do Not Disturb allow-lists) - an email
/// address or phone number, described by <paramref name="HandleType"/>.
/// </param>
/// <param name="HandleType">What kind of address <paramref name="Handle"/> is.</param>
public record NotificationPerson(
    string Id,
    string DisplayName,
    string? AvatarUri = null,
    string? Handle = null,
    NotificationPersonHandleType HandleType = NotificationPersonHandleType.Unknown
);


/// <summary>
/// The kind of address in <see cref="NotificationPerson.Handle"/>.
/// </summary>
public enum NotificationPersonHandleType
{
    /// <summary>
    /// An app-specific handle (a user name) - not matched against contacts.
    /// </summary>
    Unknown,

    /// <summary>
    /// An email address (iOS INPersonHandleType.EmailAddress, Android mailto: person URI).
    /// </summary>
    EmailAddress,

    /// <summary>
    /// A phone number (iOS INPersonHandleType.PhoneNumber, Android tel: person URI).
    /// </summary>
    PhoneNumber
}
