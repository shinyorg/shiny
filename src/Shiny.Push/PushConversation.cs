using System;
using System.Collections.Generic;

namespace Shiny.Push;


/// <summary>
/// The sender of a communication (messaging) push.
/// </summary>
/// <param name="Id">The sender's stable id (<see cref="PushConversation.SenderIdKey"/>).</param>
/// <param name="DisplayName">The sender's name (<see cref="PushConversation.SenderNameKey"/>).</param>
/// <param name="ImageUri">The sender's avatar, an http(s) URL (<see cref="PushConversation.SenderImageKey"/>).</param>
/// <param name="Handle">An email address or phone number the system can match to a contact (<see cref="PushConversation.SenderHandleKey"/>).</param>
public record PushSender(
    string Id,
    string DisplayName,
    string? ImageUri = null,
    string? Handle = null
);


/// <summary>
/// The conversation a communication (messaging) push belongs to, read from the payload keys below. iOS: the stock
/// notification service extension (ShinyPushServiceExtension) turns such a push into a communication notification -
/// the sender's avatar, Focus allow-lists. Android: <c>AndroidPushNotification.CreateBuilderAsync</c> /
/// <c>SendDefaultAsync</c> show it as a MessagingStyle conversation.
/// </summary>
/// <param name="Sender">Who sent the message.</param>
/// <param name="ConversationId">The conversation's id (<see cref="ConversationIdKey"/>) - defaults to the sender's id, a one-to-one conversation.</param>
/// <param name="ConversationTitle">A group conversation's name (<see cref="ConversationTitleKey"/>); setting it shows the push as a group conversation.</param>
public record PushConversation(
    PushSender Sender,
    string ConversationId,
    string? ConversationTitle = null
)
{
    /// <summary>The payload key of the sender's id - required.</summary>
    public const string SenderIdKey = "shiny.sender.id";

    /// <summary>The payload key of the sender's display name - required.</summary>
    public const string SenderNameKey = "shiny.sender.name";

    /// <summary>The payload key of the sender's avatar URL (http/https).</summary>
    public const string SenderImageKey = "shiny.sender.image";

    /// <summary>The payload key of the sender's email address or phone number.</summary>
    public const string SenderHandleKey = "shiny.sender.handle";

    /// <summary>The payload key of the conversation id.</summary>
    public const string ConversationIdKey = "shiny.conversation.id";

    /// <summary>The payload key of a group conversation's name.</summary>
    public const string ConversationTitleKey = "shiny.conversation.title";


    /// <summary>
    /// True when the push should show as a group conversation
    /// </summary>
    public bool IsGroup => !String.IsNullOrWhiteSpace(this.ConversationTitle);


    /// <summary>
    /// Reads the conversation from push data. Null unless both <see cref="SenderIdKey"/> and <see cref="SenderNameKey"/>
    /// are set; an avatar that isn't an http(s) URL is ignored.
    /// </summary>
    public static PushConversation? Find(IDictionary<string, string>? data)
    {
        if (data == null)
            return null;

        var id = Get(data, SenderIdKey);
        var name = Get(data, SenderNameKey);
        if (id == null || name == null)
            return null;

        var image = Get(data, SenderImageKey);
        var sender = new PushSender(
            id,
            name,
            PushImages.IsWebUrl(image) ? image : null,
            Get(data, SenderHandleKey)
        );

        return new PushConversation(
            sender,
            Get(data, ConversationIdKey) ?? id,
            Get(data, ConversationTitleKey)
        );
    }


    /// <summary>
    /// The person URI Android matches against contacts: "mailto:" for a handle with an @, "tel:" for one made of phone
    /// number characters (digits, +, spaces, -, ., parentheses). Null for any other handle (a user name) or none.
    /// The iOS extension applies the same rule to pick the INPersonHandle type.
    /// </summary>
    public static string? GetHandleUri(string? handle)
    {
        if (String.IsNullOrWhiteSpace(handle))
            return null;

        var value = handle.Trim();
        if (value.Contains('@'))
            return "mailto:" + value;

        var hasDigit = false;
        var phone = true;
        foreach (var c in value)
        {
            hasDigit |= Char.IsAsciiDigit(c);
            phone &= Char.IsAsciiDigit(c) || c is '+' or ' ' or '-' or '.' or '(' or ')';
        }
        return phone && hasDigit ? "tel:" + value : null;
    }


    static string? Get(IDictionary<string, string> data, string key)
        => data.TryGetValue(key, out var value) && !String.IsNullOrWhiteSpace(value) ? value.Trim() : null;
}
