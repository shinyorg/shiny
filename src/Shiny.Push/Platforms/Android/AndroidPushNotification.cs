using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Graphics;
using AndroidX.Core.App;
using AndroidX.Core.Content;
using AndroidX.Core.Content.PM;
using AndroidX.Core.Graphics.Drawable;
using Firebase.Messaging;
using Person = AndroidX.Core.App.Person;

namespace Shiny.Push;


public record AndroidPushNotification(
    Notification? Notification,
    RemoteMessage NativeMessage,
    FirebaseConfig Config,
    AndroidPlatform Platform
) : PushNotification(NativeMessage.Data, Notification)
{

    public NotificationCompat.Builder CreateBuilder()
    {
        var not = this.NativeMessage.GetNotification();
        var channelId = this.GetChannelId(not?.ChannelId);
        var builder = new NotificationCompat.Builder(this.Platform.AppContext, channelId)!;

        // the tap intent and small icon are set for data-only messages too: Android refuses to post a notification
        // without a small icon, so a builder an app fills in from a data message must already have one.
        // The default action is the one PushManager listens for (FirebaseConfig.IntentAction), and the intent is
        // limited to this app - every Shiny app declares the same action, so an open intent could reach another one
        var intent = new Intent(not?.ClickAction ?? this.Config.IntentAction ?? ShinyPushIntents.NotificationClickAction);
        intent.SetPackage(this.Platform.AppContext.PackageName);
        foreach (var item in this.NativeMessage.Data)
            intent.PutExtra(item.Key, item.Value);

        // PendingIntent equality ignores extras, so every push needs its own request code - with a shared one the
        // second notification on screen was handed the first one's PendingIntent (and data)
        var pendingIntent = PendingIntent.GetActivity(
            this.Platform.AppContext,
            this.NativeMessage.MessageId?.GetHashCode() ?? Environment.TickCount,
            intent,
            PendingIntentFlags.OneShot | PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable
        );
        builder.SetContentIntent(pendingIntent);

        // a message icon that isn't a drawable in this app falls back to the default - without a small icon the
        // notification is refused
        var iconId = not == null || not.Icon.IsEmpty() ? 0 : this.Platform.GetDrawableByName(not.Icon!);
        if (iconId <= 0)
            iconId = this.Platform.GetDrawableByName("notification");

        if (iconId <= 0)
            iconId = this.Platform.AppContext.ApplicationInfo!.Icon;

        if (iconId > 0)
            builder.SetSmallIcon(iconId);

        if (not != null)
        {
            builder.SetContentTitle(not.Title);

            if (!not.Body.IsEmpty())
                builder.SetContentText(not.Body);

            if (!not.Ticker.IsEmpty())
                builder.SetTicker(not.Ticker);

            if (!not.Color.IsEmpty())
            {
                var colorId = this.Platform
                    .AppContext
                    .Resources!
                    .GetIdentifier(
                        not.Color,
                        "color",
                        this.Platform.AppContext.PackageName
                    );

                // SetColor takes the color value, not its resource id; FCM also allows a #RRGGBB value here
                if (colorId > 0)
                    builder.SetColor(AndroidX.Core.Content.ContextCompat.GetColor(this.Platform.AppContext, colorId));
                else
                    TrySetColor(builder, not.Color!);
            }
        }
        return builder;
    }


    // the same fallback FCM uses for the notifications it shows itself
    const string FallbackChannelId = "fcm_fallback_notification_channel";
    const string ManifestDefaultChannelKey = "com.google.firebase.messaging.default_notification_channel_id";

    /// <summary>
    /// The message's channel when it exists, otherwise FirebaseConfig.DefaultChannel, the manifest's
    /// default_notification_channel_id, and finally FCM's own fallback channel (created when missing) - API 26+ drops a
    /// notification posted to a channel that doesn't exist.
    /// </summary>
    string GetChannelId(string? messageChannelId)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26))
            return messageChannelId ?? this.Config.DefaultChannel?.Id ?? FallbackChannelId;

        // not disposed: system services come back as one cached peer shared by every caller
        var manager = this.Platform.GetSystemService<NotificationManager>(Context.NotificationService);
        var candidates = new[]
        {
            messageChannelId,
            this.Config.DefaultChannel?.Id,
            this.GetManifestDefaultChannelId()
        };
        var existing = candidates.FirstOrDefault(x => !x.IsEmpty() && manager.GetNotificationChannel(x!) != null);
        if (existing != null)
            return existing;

        if (manager.GetNotificationChannel(FallbackChannelId) == null)
        {
            var label = this.GetFallbackChannelLabel();
            using var channel = new NotificationChannel(FallbackChannelId, label, NotificationImportance.Default);
            manager.CreateNotificationChannel(channel);
        }
        return FallbackChannelId;
    }


    string? GetManifestDefaultChannelId()
    {
        try
        {
            var context = this.Platform.AppContext;
            var info = context.PackageManager!.GetApplicationInfo(context.PackageName!, Android.Content.PM.PackageInfoFlags.MetaData);
            return info.MetaData?.GetString(ManifestDefaultChannelKey);
        }
        catch (Exception)
        {
            return null;
        }
    }


    string GetFallbackChannelLabel()
    {
        // Firebase ships the label (localized) as a string resource
        var context = this.Platform.AppContext;
        var id = context.Resources!.GetIdentifier("fcm_fallback_notification_channel_label", "string", context.PackageName);
        return id > 0 ? context.GetString(id) : "Miscellaneous";
    }


    static void TrySetColor(NotificationCompat.Builder builder, string color)
    {
        try
        {
            builder.SetColor(Color.ParseColor(color).ToArgb());
        }
        catch (Java.Lang.IllegalArgumentException)
        {
            // not a color resource name or a #RRGGBB value - leave the default
        }
    }


    /// <summary>
    /// The push image URL - FCM's notification image, otherwise the first FirebaseConfig.ImageKeys (default
    /// <see cref="PushImages.DefaultKeys"/>) data value that is an http(s) URL. Also set for data-only messages.
    /// </summary>
    public string? ImageUri => this.Notification?.ImageUri ?? PushImages.Find(this.NativeMessage.Data, this.Config.ImageKeys);


    /// <summary>
    /// Downloads <see cref="ImageUri"/> as a bitmap scaled down for a notification. Null when there is no image or it
    /// can't be downloaded or decoded - a notification should still go out without it.
    /// </summary>
    public async Task<Bitmap?> LoadImageAsync(CancellationToken cancelToken = default)
    {
        var uri = this.ImageUri;
        if (uri == null)
            return null;

        try
        {
            return await PushImageLoader.TryLoad(uri, cancelToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancelToken.IsCancellationRequested)
        {
            return null;
        }
    }


    /// <summary>
    /// <see cref="CreateBuilder"/> plus, for a communication push (<see cref="PushNotification.Conversation"/>), a
    /// MessagingStyle conversation (<see cref="TryApplyConversationAsync"/>) - otherwise the push image (when there is
    /// one) as a BigPictureStyle and large icon.
    /// </summary>
    public async Task<NotificationCompat.Builder> CreateBuilderAsync(CancellationToken cancelToken = default)
    {
        var builder = this.CreateBuilder();
        if (await this.TryApplyConversationAsync(builder, cancelToken: cancelToken).ConfigureAwait(false))
            return builder;

        var bitmap = await this.LoadImageAsync(cancelToken).ConfigureAwait(false);
        if (bitmap != null)
        {
            // the large icon shows while collapsed and gives way to the picture once expanded
            var style = new NotificationCompat.BigPictureStyle();
            style.BigPicture(bitmap);
            style.BigLargeIcon((Bitmap?)null);
            builder.SetLargeIcon(bitmap);
            builder.SetStyle(style);
        }
        return builder;
    }


    /// <summary>
    /// Shows a communication push (<see cref="PushNotification.Conversation"/>, from the shiny.sender.* /
    /// shiny.conversation.* keys) as a conversation: a MessagingStyle message from the sender (with the avatar
    /// downloaded from shiny.sender.image) filed under a long-lived conversation shortcut, so Android lists it in the
    /// Conversations section. Returns false and leaves the builder alone when the push has no conversation or no text.
    /// </summary>
    /// <param name="builder">The notification being built, e.g. from <see cref="CreateBuilder"/>.</param>
    /// <param name="message">The message text - defaults to the notification body.</param>
    /// <param name="userDisplayName">The name MessagingStyle gives the device's user, shown next to replies they send.</param>
    /// <param name="cancelToken">Cancels the avatar download.</param>
    public async Task<bool> TryApplyConversationAsync(
        NotificationCompat.Builder builder,
        string? message = null,
        string userDisplayName = "You",
        CancellationToken cancelToken = default
    )
    {
        var conversation = this.Conversation;
        var text = message ?? this.Notification?.Message;
        if (conversation == null || text.IsEmpty())
            return false;

        IconCompat? avatar = null;
        if (conversation.Sender.ImageUri != null)
        {
            try
            {
                var bitmap = await PushImageLoader.TryLoad(conversation.Sender.ImageUri, cancelToken).ConfigureAwait(false);
                if (bitmap != null)
                    avatar = IconCompat.CreateWithBitmap(bitmap);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancelToken.IsCancellationRequested)
            {
                // no avatar - the conversation still shows
            }
        }

        var sender = CreatePerson(conversation.Sender, avatar);
        var userBuilder = new Person.Builder();
        userBuilder.SetName(userDisplayName.IsEmpty() ? "You" : userDisplayName);

        var style = new NotificationCompat.MessagingStyle(userBuilder.Build()!);
        if (conversation.IsGroup)
        {
            style.SetGroupConversation(true);
            style.SetConversationTitle(conversation.ConversationTitle);
        }
        style.AddMessage(text, Java.Lang.JavaSystem.CurrentTimeMillis(), sender);

        builder.SetStyle(style);
        builder.SetContentText(text);
        builder.SetCategory(NotificationCompat.CategoryMessage);

        if (this.TryPublishShortcut(conversation, sender, avatar))
        {
            builder.SetShortcutId(conversation.ConversationId);
            builder.SetLocusId(new LocusIdCompat(conversation.ConversationId));
        }
        return true;
    }


    bool TryPublishShortcut(PushConversation conversation, Person sender, IconCompat? avatar)
    {
        try
        {
            var context = this.Platform.AppContext;
            var launch = context.PackageManager?.GetLaunchIntentForPackage(context.PackageName!);
            if (launch == null)
                return false;

            // a shortcut intent needs an action; the launch intent carries ACTION_MAIN
            var shortcut = new ShortcutInfoCompat.Builder(context, conversation.ConversationId);
            shortcut.SetShortLabel(conversation.ConversationTitle ?? conversation.Sender.DisplayName);
            shortcut.SetLongLived(true);
            shortcut.SetIsConversation();
            shortcut.SetLocusId(new LocusIdCompat(conversation.ConversationId));
            shortcut.SetPerson(sender);
            shortcut.SetIntent(launch);
            if (avatar != null)
                shortcut.SetIcon(avatar);

            ShortcutManagerCompat.PushDynamicShortcut(context, shortcut.Build()!);
            return true;
        }
        catch (Exception)
        {
            // without the shortcut the message still shows, as an ordinary MessagingStyle notification
            return false;
        }
    }


    static Person CreatePerson(PushSender sender, IconCompat? avatar)
    {
        var builder = new Person.Builder();
        builder.SetKey(sender.Id);
        builder.SetName(sender.DisplayName);

        var uri = PushConversation.GetHandleUri(sender.Handle);
        if (uri != null)
            builder.SetUri(uri);

        if (avatar != null)
            builder.SetIcon(avatar);

        return builder.Build()!;
    }


    public void Notify(int notificationId, NotificationCompat.Builder builder)
    {
        // not disposed: system services come back as one cached peer shared by every caller
        var service = this.Platform.GetSystemService<NotificationManager>(Context.NotificationService);
        service.Notify(notificationId, builder.Build());
    }


    /// <summary>
    /// This will create the default builder and send it. A data-only message has nothing to show, so nothing is
    /// posted - build one yourself from <see cref="CreateBuilder"/> and the data.
    /// </summary>
    public void SendDefault(int notificationId)
    {
        if (this.NativeMessage.GetNotification() == null)
            return;

        var builder = this.CreateBuilder();
        this.Notify(notificationId, builder);
    }


    /// <summary>
    /// Builds the default notification with the push image (<see cref="CreateBuilderAsync"/>) and sends it
    /// </summary>
    public async Task SendDefaultAsync(int notificationId, CancellationToken cancelToken = default)
    {
        // a data-only message has nothing to show (see SendDefault)
        if (this.NativeMessage.GetNotification() == null)
            return;

        var builder = await this.CreateBuilderAsync(cancelToken).ConfigureAwait(false);
        this.Notify(notificationId, builder);
    }
}
