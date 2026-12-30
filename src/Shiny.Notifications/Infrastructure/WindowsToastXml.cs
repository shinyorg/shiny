using System;
using System.Linq;
using System.Text;

namespace Shiny.Notifications;


/// <summary>
/// The Windows toast XML, kept off the Windows APIs so it is unit tested on every platform
/// (tests/Shiny.Notifications.Tests, WindowsToastXmlTests).
/// </summary>
static class WindowsToastXml
{
    /// <summary>Without a banner or the list there is nothing to show - the toast isn't raised.</summary>
    internal static bool IsHidden(NotificationPresentation presentation)
        => (presentation & (NotificationPresentation.Banner | NotificationPresentation.List)) == 0;


    internal static string Build(Notification notification, Channel channel, string? imagePath)
    {
        var sb = new StringBuilder();
        sb.Append("<toast");

        var scenario = channel.Importance switch
        {
            ChannelImportance.Critical => "urgent",
            ChannelImportance.High => "reminder",
            _ => null
        };
        if (scenario != null)
            sb.Append($" scenario=\"{scenario}\"");

        if (notification.Payload?.Any() ?? false)
        {
            var launchArgs = string.Join("&amp;", notification.Payload.Select(kv => $"{Escape(kv.Key)}={Escape(kv.Value)}"));
            sb.Append($" launch=\"{launchArgs}\"");
        }
        sb.Append('>');

        sb.Append("<visual><binding template=\"ToastGeneric\">");
        if (!notification.Title.IsEmpty())
            sb.Append($"<text>{Escape(notification.Title!)}</text>");
        if (!notification.Subtitle.IsEmpty())
            sb.Append($"<text>{Escape(notification.Subtitle!)}</text>");
        if (!notification.Message.IsEmpty())
            sb.Append($"<text>{Escape(notification.Message!)}</text>");

        if (imagePath != null)
            sb.Append($"<image placement=\"hero\" src=\"{Escape(new Uri(imagePath).AbsoluteUri)}\" />");
        sb.Append("</binding></visual>");

        if (channel.Actions.Any())
        {
            sb.Append("<actions>");
            foreach (var action in channel.Actions)
            {
                var icon = action.Icon.IsEmpty() ? String.Empty : $" imageUri=\"{Escape(action.Icon!)}\"";
                switch (action.ActionType)
                {
                    case ChannelActionType.TextReply:
                        var placeholder = action.TextInputPlaceholder.IsEmpty() ? action.Title : action.TextInputPlaceholder!;
                        sb.Append($"<input id=\"{Escape(action.Identifier)}\" type=\"text\" placeHolderContent=\"{Escape(placeholder)}\" />");
                        sb.Append($"<action content=\"{Escape(action.Title)}\" arguments=\"action={Escape(action.Identifier)}\" hint-inputId=\"{Escape(action.Identifier)}\"{icon} />");
                        break;

                    default:
                        sb.Append($"<action content=\"{Escape(action.Title)}\" arguments=\"action={Escape(action.Identifier)}\"{icon} />");
                        break;
                }
            }
            sb.Append("</actions>");
        }

        if (!notification.Sound.IsEmpty())
        {
            // the notification's own sound wins over the channel's
            sb.Append($"<audio src=\"{Escape(notification.Sound!)}\" />");
        }
        else
        {
            switch (channel.Sound)
            {
                case ChannelSound.None:
                    sb.Append("<audio silent=\"true\" />");
                    break;

                case ChannelSound.High:
                    sb.Append("<audio src=\"ms-winsoundevent:Notification.Looping.Alarm\" loop=\"true\" />");
                    break;

                case ChannelSound.Custom when !channel.CustomSoundPath.IsEmpty():
                    sb.Append($"<audio src=\"{Escape(channel.CustomSoundPath!)}\" />");
                    break;
            }
        }

        sb.Append("</toast>");
        return sb.ToString();
    }


    static string Escape(string value) => System.Security.SecurityElement.Escape(value) ?? value;
}
