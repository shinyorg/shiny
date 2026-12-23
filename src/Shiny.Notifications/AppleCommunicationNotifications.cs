#if APPLE
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Foundation;
using Intents;
using Microsoft.Extensions.Logging;
using UserNotifications;

namespace Shiny.Notifications;


/// <summary>
/// Turns a notification with a <see cref="Notification.Sender"/> into a communication notification: an incoming
/// INSendMessageIntent is donated and the content is updated from it, so the system shows the sender's avatar and
/// Focus can let the sender through. Needs the com.apple.developer.usernotifications.communication entitlement and
/// INSendMessageIntent in NSUserActivityTypes - without them iOS refuses the update and the notification goes out as
/// an ordinary one.
/// </summary>
static class AppleCommunicationNotifications
{
    public static async Task<UNNotificationContent> TryApply(Notification notification, UNMutableNotificationContent content, string cacheDirectory, ILogger logger)
    {
        if (notification.Sender == null)
            return content;

        try
        {
            var avatar = await LoadImage(notification.Sender, notification.Id, cacheDirectory, logger).ConfigureAwait(false);
            var intent = CreateIntent(notification, avatar);

            var interaction = new INInteraction(intent, null)
            {
                Direction = INInteractionDirection.Incoming
            };
            try
            {
                await interaction.DonateInteractionAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // the content can still be updated without the donation - it only feeds Siri suggestions and Focus
                logger.LogDebug(ex, "Could not donate the message interaction for notification {NotificationId}", notification.Id);
            }

            var updated = content.Update(intent, out var error);
            if (error != null || updated == null)
            {
                logger.LogWarning(
                    "Notification {NotificationId} was sent as an ordinary notification - iOS refused the communication update ({Error}). The app needs the com.apple.developer.usernotifications.communication entitlement and INSendMessageIntent in NSUserActivityTypes (<ShinyNotificationsCommunication>true</ShinyNotificationsCommunication>)",
                    notification.Id,
                    error?.LocalizedDescription
                );
                return content;
            }
            return updated;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Notification {NotificationId} was sent as an ordinary notification - the communication update failed", notification.Id);
            return content;
        }
    }


    public static INSendMessageIntent CreateIntent(Notification notification, INImage? avatar)
    {
        var sender = CreatePerson(notification.Sender!, avatar);
        var recipients = notification.Recipients?.Select(x => CreatePerson(x, null)).ToArray();
        var groupName = notification.ConversationTitle.IsEmpty() ? null : new INSpeakableString(notification.ConversationTitle!);

        return new INSendMessageIntent(
            recipients,
            INOutgoingMessageType.Text,
            notification.Message,
            groupName,
            notification.GetConversationId(),
            null,
            sender,
            null
        );
    }


    public static INPerson CreatePerson(NotificationPerson person, INImage? image)
    {
        var handle = new INPersonHandle(
            person.Handle.IsEmpty() ? person.Id : person.Handle!.Trim(),
            person.Handle.IsEmpty() ? INPersonHandleType.Unknown : person.HandleType switch
            {
                NotificationPersonHandleType.EmailAddress => INPersonHandleType.EmailAddress,
                NotificationPersonHandleType.PhoneNumber => INPersonHandleType.PhoneNumber,
                _ => INPersonHandleType.Unknown
            }
        );

        return new INPerson(
            handle,
            null,
            person.DisplayName,
            image,
            null,
            person.Id,
            false,
            INPersonSuggestionType.None
        );
    }


    static async Task<INImage?> LoadImage(NotificationPerson person, int notificationId, string cacheDirectory, ILogger logger)
    {
        if (person.AvatarUri.IsEmpty())
            return null;

        var path = await NotificationImages
            .TryStore(person.AvatarUri!, cacheDirectory, $"{notificationId}-sender-{Guid.NewGuid():N}", logger)
            .ConfigureAwait(false);

        if (path == null)
            return null;

        try
        {
            var data = NSData.FromFile(path);
            return data == null ? null : INImage.FromData(data);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
#endif
