using System;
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
        var channelId = not?.ChannelId ?? this.Config.DefaultChannel?.Id;
        var builder = new NotificationCompat.Builder(this.Platform.AppContext, channelId!)!;

        // the tap intent and small icon are set for data-only messages too: Android refuses to post a notification
        // without a small icon, so a builder an app fills in from a data message must already have one
        var intent = new Intent(not?.ClickAction ?? ShinyPushIntents.NotificationClickAction);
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

        if (not == null || not.Icon.IsEmpty())
        {
            var id = this.Platform.GetDrawableByName("notification");
            if (id > 0)
            {
                builder.SetSmallIcon(id);
            }
            else if (this.Platform.AppContext.ApplicationInfo!.Icon > 0)
            {
                builder.SetSmallIcon(this.Platform.AppContext.ApplicationInfo!.Icon);
            }
        }
        else
        {
            var drawableId = this.Platform.GetDrawableByName(not.Icon);
            builder.SetSmallIcon(drawableId);
        }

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
