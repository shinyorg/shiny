using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Graphics;
using AndroidX.Core.App;
using AndroidX.Core.Content;
using AndroidX.Core.Content.PM;
using AndroidX.Core.Graphics.Drawable;
using Java.Lang;
using Microsoft.Extensions.Logging;
using Shiny.Extensions.Stores;
using Person = AndroidX.Core.App.Person;
using TaskStackBuilder = AndroidX.Core.App.TaskStackBuilder;

namespace Shiny.Notifications;


public class AndroidNotificationManager
{
    public NotificationManagerCompat NativeManager { get; }
    readonly AndroidPlatform platform;
    readonly IChannelManager channelManager;
    readonly ISerializer serializer;
    readonly ILogger logger;
    readonly object summaryLock = new();


    public AndroidNotificationManager(
        AndroidPlatform platform,
        IChannelManager channelManager,
        ISerializer serializer,
        ILogger<AndroidNotificationManager> logger
    ) : this(platform, channelManager, serializer, new AndroidConfiguration(), logger)
    {
    }


    public AndroidNotificationManager(
        AndroidPlatform platform,
        IChannelManager channelManager,
        ISerializer serializer,
        AndroidConfiguration configuration,
        ILogger<AndroidNotificationManager> logger
    )
    {
        this.platform = platform;
        this.NativeManager = NotificationManagerCompat.From(this.platform.AppContext);
        this.channelManager = channelManager;
        this.serializer = serializer;
        this.Configuration = configuration;
        this.logger = logger;
    }


    /// <summary>
    /// The Android options (group summaries, MessagingStyle)
    /// </summary>
    public AndroidConfiguration Configuration { get; }


    public virtual void Send(AndroidNotification notification)
    {
        // the channel may have been removed since the notification was scheduled - fall back to the default channel
        var channel = this.channelManager.Get(notification.Channel ?? Channel.Default.Identifier)
            ?? this.channelManager.Get(Channel.Default.Identifier)!;
        var builder = this.CreateNativeBuilder(notification, channel);
        this.Notify(notification, builder.Build()!);
    }


    /// <summary>
    /// Shows the notification and brings its group's summary up to date (<see cref="AndroidConfiguration.AutoGroupSummary"/>)
    /// </summary>
    public virtual void Notify(AndroidNotification notification, Android.App.Notification native)
    {
        this.NativeManager.Notify(notification.Id, native);

        if (!notification.Thread.IsEmpty())
        {
            var posted = new GroupedNotification(
                notification.Id,
                notification.Thread,
                notification.Title,
                notification.Message,
                JavaSystem.CurrentTimeMillis(),
                native.ChannelId
            );
            this.UpdateGroupSummary(notification.Thread!, posted, null, notification.SmallIconResourceName);
        }
    }


    /// <summary>
    /// Removes a notification from the screen and brings its group's summary up to date
    /// </summary>
    public virtual void CancelDisplayed(int notificationId)
    {
        string? group = null;
        if (this.Configuration.AutoGroupSummary)
        {
            group = this.GetActive()
                .Where(x => x.Tag == null && x.Id == notificationId)
                .Select(x => NotificationCompat.GetGroup(x.Notification!))
                .FirstOrDefault();
        }

        this.NativeManager.Cancel(notificationId);
        if (!group.IsEmpty())
            this.UpdateGroupSummary(group!, null, notificationId, null);
    }


    /// <summary>
    /// Posts, updates or removes the summary notification of <paramref name="group"/> - see <see cref="AndroidConfiguration.AutoGroupSummary"/>
    /// </summary>
    void UpdateGroupSummary(string group, GroupedNotification? posted, int? removedId, string? smallIconResourceName)
    {
        if (!this.Configuration.AutoGroupSummary)
            return;

        try
        {
            lock (this.summaryLock)
            {
                var summaryId = NotificationGroupSummary.GetSummaryId(group);
                var active = this.GetActive();
                var summaryShowing = active.Any(x => x.Tag == NotificationGroupSummary.Tag && x.Id == summaryId);
                var members = active
                    .Where(x => x.Tag == null && x.Notification != null && !NotificationCompat.IsGroupSummary(x.Notification))
                    .Select(x => new GroupedNotification(
                        x.Id,
                        NotificationCompat.GetGroup(x.Notification!),
                        x.Notification!.Extras?.GetCharSequence(NotificationCompat.ExtraTitle)?.ToString(),
                        x.Notification!.Extras?.GetCharSequence(NotificationCompat.ExtraText)?.ToString(),
                        x.PostTime,
                        x.Notification!.ChannelId
                    ))
                    .ToList();

                var plan = NotificationGroupSummary.Plan(members, group, summaryShowing, posted, removedId, this.Configuration.GroupSummaryMaxLines);
                switch (plan.Action)
                {
                    case GroupSummaryAction.Post:
                        var summary = this.CreateGroupSummaryBuilder(group, plan, smallIconResourceName);
                        this.NativeManager.Notify(NotificationGroupSummary.Tag, summaryId, summary.Build());
                        break;

                    case GroupSummaryAction.Cancel:
                        this.NativeManager.Cancel(NotificationGroupSummary.Tag, summaryId);
                        break;
                }
            }
        }
        catch (System.Exception ex)
        {
            // the notification itself is already showing - a summary that can't be posted must not fail the send
            this.logger.LogWarning(ex, "Could not update the summary of notification group {Group}", group);
        }
    }


    /// <summary>
    /// Builds a group's summary notification - an InboxStyle of the newest notifications, titled with
    /// <see cref="AndroidConfiguration.GroupSummaryTextFormat"/>
    /// </summary>
    NotificationCompat.Builder CreateGroupSummaryBuilder(string group, GroupSummaryPlan plan, string? smallIconResourceName)
    {
        var channelId = plan.ChannelId ?? Channel.Default.Identifier;
        var title = NotificationGroupSummary.FormatSummaryText(this.Configuration.GroupSummaryTextFormat, plan.Count);

        var style = new NotificationCompat.InboxStyle();
        style.SetBigContentTitle(title);
        foreach (var line in plan.Lines)
            style.AddLine(line);

        var builder = new NotificationCompat.Builder(this.platform.AppContext, channelId);
        builder.SetContentTitle(title);
        builder.SetSmallIcon(this.GetSummarySmallIcon(smallIconResourceName));
        builder.SetGroup(group);
        builder.SetGroupSummary(true);
        // the children already alerted - the summary itself stays silent
        builder.SetGroupAlertBehavior(NotificationCompat.GroupAlertChildren);
        builder.SetOnlyAlertOnce(true);
        builder.SetAutoCancel(true);
        builder.SetNumber(plan.Count);
        builder.SetStyle(style);

        if (plan.Lines.Count > 0)
            builder.SetContentText(plan.Lines[0]);

        var launch = this.platform.AppContext.PackageManager?.GetLaunchIntentForPackage(this.platform.AppContext.PackageName!);
        if (launch != null)
        {
            launch.AddCategory(GroupSummaryCategory + group);
            var pending = PendingIntent.GetActivity(
                this.platform.AppContext,
                NotificationGroupSummary.GetSummaryId(group),
                launch,
                this.platform.GetPendingIntentFlags(PendingIntentFlags.UpdateCurrent)
            );
            builder.SetContentIntent(pending);
        }
        return builder;
    }
    const string GroupSummaryCategory = "com.shiny.notifications.GROUP_SUMMARY.";


    int GetSummarySmallIcon(string? smallIconResourceName)
    {
        try
        {
            return this.platform.GetSmallIconResource(smallIconResourceName);
        }
        catch (ArgumentException)
        {
            return this.platform.GetSmallIconResource(null);
        }
    }


    IList<Android.Service.Notification.StatusBarNotification> GetActive()
        => this.NativeManager.ActiveNotifications ?? new List<Android.Service.Notification.StatusBarNotification>(0);


    /// <summary>
    /// Adds the user's reply to a communication notification's conversation and shows it again, quietly - Android keeps
    /// a reply spinner on the notification until it is updated. Returns false (nothing changed) when the notification
    /// is no longer on screen or isn't a MessagingStyle notification.
    /// </summary>
    public virtual bool TryAppendReply(int notificationId, string reply)
    {
        try
        {
            var active = this.GetActive()
                .Where(x => x.Tag == null && x.Id == notificationId && x.Notification != null)
                .Select(x => x.Notification!)
                .FirstOrDefault();

            if (active == null)
                return false;

            var style = NotificationCompat.MessagingStyle.ExtractMessagingStyleFromNotification(active);
            if (style == null)
                return false;

            // a null person is the device's user
            style.AddMessage(reply, JavaSystem.CurrentTimeMillis(), (Person?)null);
            var builder = new NotificationCompat.Builder(this.platform.AppContext, active);
            builder.SetStyle(style);
            builder.SetOnlyAlertOnce(true);

            this.NativeManager.Notify(notificationId, builder.Build()!);
            return true;
        }
        catch (System.Exception ex)
        {
            this.logger.LogWarning(ex, "Could not add the reply to notification {NotificationId}", notificationId);
            return false;
        }
    }


    public virtual NotificationCompat.Builder CreateNativeBuilder(AndroidNotification notification, Channel channel)
    {
        var builder = new NotificationCompat.Builder(this.platform.AppContext, channel.Identifier);
        this.ApplyChannel(builder, notification, channel);

        builder
            .SetContentTitle(notification.Title)
            .SetContentIntent(this.GetLaunchPendingIntent(notification))
            .SetSmallIcon(this.platform.GetSmallIconResource(notification.SmallIconResourceName))
            .SetAutoCancel(notification.AutoCancel)
            .SetOngoing(notification.OnGoing);

        if (!notification.Category.IsEmpty())
            builder.SetCategory(notification.Category);

        if (!notification.Thread.IsEmpty())
            builder.SetGroup(notification.Thread);

        //if (notification.BadgeCount != null)
        //{
        //    // channel needs badge too
        //    builder
        //        .SetBadgeIconType(NotificationCompat.BadgeIconSmall)
        //        .SetNumber(notification.BadgeCount.Value);
        //}

        if (!notification.Ticker.IsEmpty())
            builder.SetTicker(notification.Ticker);

        // the image, stored by StoreImage when the notification was sent, takes the style over from big text - and a
        // conversation (MessagingStyle) takes it over from both
        var image = notification.Sender != null || notification.ImageUri.IsEmpty() ? null : this.LoadImage(notification);
        if (notification.Sender != null)
        {
            this.ApplyConversation(builder, notification);
        }
        else if (image != null)
        {
            var style = new NotificationCompat.BigPictureStyle();
            style.BigPicture(image);
            style.BigLargeIcon((Bitmap?)null);
            builder.SetStyle(style);
            builder.SetLargeIcon(image);
            builder.SetContentText(notification.Message);
        }
        else if (notification.UseBigTextStyle)
        {
            builder.SetStyle(new NotificationCompat.BigTextStyle().BigText(notification.Message));
        }
        else
        {
            builder.SetContentText(notification.Message);
        }

        if (!notification.LargeIconResourceName.IsEmpty())
        {
            var iconId = this.platform.GetResourceIdByName(notification.LargeIconResourceName!);
            if (iconId > 0)
                builder.SetLargeIcon(BitmapFactory.DecodeResource(this.platform.AppContext.Resources, iconId));
        }

        if (!notification.ColorResourceName.IsEmpty())
        {
            var color = this.platform.GetColorResourceId(notification.ColorResourceName!);
            builder.SetColor(color);
        }
        return builder;
    }


    /// <summary>
    /// Makes the notification a conversation: a MessagingStyle message from <see cref="Notification.Sender"/>, filed
    /// under a long-lived conversation shortcut so Android shows it in the Conversations section
    /// </summary>
    protected virtual void ApplyConversation(NotificationCompat.Builder builder, AndroidNotification notification)
    {
        var avatar = this.LoadAvatar(notification);
        var sender = CreatePerson(notification.Sender!, avatar);
        var userBuilder = new Person.Builder();
        userBuilder.SetName(this.Configuration.MessagingUserDisplayName.IsEmpty() ? "You" : this.Configuration.MessagingUserDisplayName);
        var user = userBuilder.Build()!;

        var style = new NotificationCompat.MessagingStyle(user);
        if (notification.IsGroupConversation())
        {
            style.SetGroupConversation(true);
            if (!notification.ConversationTitle.IsEmpty())
                style.SetConversationTitle(notification.ConversationTitle);
        }
        // sending again with the same id continues the conversation on screen - its earlier messages (and any replies)
        // stay above the new one
        foreach (var earlier in this.GetConversationHistory(notification.Id))
            style.AddMessage(earlier);

        style.AddMessage(notification.Message, JavaSystem.CurrentTimeMillis(), sender);

        // the text also feeds the collapsed view on older launchers and the group summary
        builder.SetStyle(style);
        builder.SetContentText(notification.Message);

        if (notification.Category.IsEmpty())
            builder.SetCategory(NotificationCompat.CategoryMessage);

        var shortcutId = this.PublishConversationShortcut(notification, sender, avatar);
        if (shortcutId != null)
        {
            builder.SetShortcutId(shortcutId);
            builder.SetLocusId(new LocusIdCompat(shortcutId));
        }
    }


    /// <summary>
    /// The messages of the MessagingStyle notification showing under <paramref name="notificationId"/> - empty when there
    /// is none. MessagingStyle keeps the newest 25 itself.
    /// </summary>
    protected virtual IList<NotificationCompat.MessagingStyle.Message> GetConversationHistory(int notificationId)
    {
        try
        {
            var active = this.GetActive()
                .Where(x => x.Tag == null && x.Id == notificationId && x.Notification != null)
                .Select(x => x.Notification!)
                .FirstOrDefault();

            if (active == null)
                return [];

            var style = NotificationCompat.MessagingStyle.ExtractMessagingStyleFromNotification(active);
            return style?.Messages?.ToList() ?? [];
        }
        catch (System.Exception ex)
        {
            this.logger.LogDebug(ex, "Could not read the conversation of notification {NotificationId}", notificationId);
            return [];
        }
    }


    /// <summary>
    /// Pushes the long-lived dynamic shortcut a conversation notification needs to be shown as a conversation. Returns
    /// its id, or null (logged) when it couldn't be published - the notification is still shown, as an ordinary one.
    /// </summary>
    protected virtual string? PublishConversationShortcut(AndroidNotification notification, Person sender, IconCompat? avatar)
    {
        try
        {
            var context = this.platform.AppContext;
            var launch = context.PackageManager?.GetLaunchIntentForPackage(context.PackageName!);
            if (launch == null)
                return null;

            var shortcutId = notification.GetConversationId()!;
            var label = notification.ConversationTitle.IsEmpty() ? notification.Sender!.DisplayName : notification.ConversationTitle!;
            var persons = new List<Person> { sender };
            if (notification.Recipients != null)
                persons.AddRange(notification.Recipients.Select(x => CreatePerson(x, null)));

            // a shortcut intent needs an action; the launch intent carries ACTION_MAIN
            var shortcut = new ShortcutInfoCompat.Builder(context, shortcutId);
            shortcut.SetShortLabel(label);
            shortcut.SetLongLived(true);
            shortcut.SetIsConversation();
            shortcut.SetLocusId(new LocusIdCompat(shortcutId));
            shortcut.SetPersons(persons.ToArray());
            shortcut.SetIntent(launch);

            if (avatar != null)
                shortcut.SetIcon(avatar);

            ShortcutManagerCompat.PushDynamicShortcut(context, shortcut.Build()!);
            return shortcutId;
        }
        catch (System.Exception ex)
        {
            this.logger.LogWarning(ex, "Could not publish the conversation shortcut for notification {NotificationId} - showing it without one", notification.Id);
            return null;
        }
    }


    /// <summary>
    /// Creates the AndroidX Person for a <see cref="NotificationPerson"/> - a mailto: / tel: URI from the handle lets
    /// Android match the person against contacts (Do Not Disturb priority conversations)
    /// </summary>
    public static Person CreatePerson(NotificationPerson person, IconCompat? icon)
    {
        var builder = new Person.Builder();
        builder.SetKey(person.Id);
        builder.SetName(person.DisplayName);

        var uri = GetPersonUri(person);
        if (uri != null)
            builder.SetUri(uri);

        if (icon != null)
            builder.SetIcon(icon);

        return builder.Build()!;
    }


    internal static string? GetPersonUri(NotificationPerson person)
    {
        if (person.Handle.IsEmpty())
            return null;

        return person.HandleType switch
        {
            NotificationPersonHandleType.EmailAddress => "mailto:" + person.Handle!.Trim(),
            NotificationPersonHandleType.PhoneNumber => "tel:" + person.Handle!.Trim(),
            _ => null
        };
    }


    string ImageDirectory => System.IO.Path.Combine(this.platform.AppData.FullName, "shiny-notification-images");
    static string AvatarName(int notificationId) => notificationId + "-sender";


    /// <summary>
    /// Copies or downloads <see cref="Notification.ImageUri"/> (and the sender's avatar) into app storage, where
    /// <see cref="CreateNativeBuilder"/> reads it - also when an alarm or geofence shows the notification later with
    /// no time to download.
    /// </summary>
    public virtual async Task StoreImage(Notification notification)
    {
        if (notification.ImageUri.IsEmpty())
            NotificationImages.Delete(this.ImageDirectory, notification.Id.ToString());
        else
            await NotificationImages.TryStore(notification.ImageUri!, this.ImageDirectory, notification.Id.ToString(), this.logger).ConfigureAwait(false);

        var avatar = notification.Sender?.AvatarUri;
        if (avatar.IsEmpty())
            NotificationImages.Delete(this.ImageDirectory, AvatarName(notification.Id));
        else
            await NotificationImages.TryStore(avatar!, this.ImageDirectory, AvatarName(notification.Id), this.logger).ConfigureAwait(false);
    }


    /// <summary>
    /// Removes the images <see cref="StoreImage"/> stored for the notification
    /// </summary>
    public virtual void DeleteImage(int notificationId)
    {
        NotificationImages.Delete(this.ImageDirectory, notificationId.ToString());
        NotificationImages.Delete(this.ImageDirectory, AvatarName(notificationId));
    }


    /// <summary>
    /// The sender's avatar stored by <see cref="StoreImage"/>, as an icon - null when there is none or it can't be decoded
    /// </summary>
    protected virtual IconCompat? LoadAvatar(Notification notification)
    {
        var path = NotificationImages.Find(this.ImageDirectory, AvatarName(notification.Id));
        if (path == null)
            return null;

        try
        {
            // Android crops conversation avatars to a circle at a few dozen dp - no point keeping a full size photo
            var bitmap = PlatformExtensions.DecodeNotificationImage(path, 256);
            return bitmap == null ? null : IconCompat.CreateWithBitmap(bitmap);
        }
        catch (System.Exception ex)
        {
            this.logger.LogWarning(ex, "Sender avatar for notification {NotificationId} could not be decoded - showing it without the avatar", notification.Id);
            return null;
        }
    }


    protected virtual Bitmap? LoadImage(Notification notification)
    {
        var path = NotificationImages.Find(this.ImageDirectory, notification.Id.ToString());
        if (path == null)
            return null;

        try
        {
            return PlatformExtensions.DecodeNotificationImage(path);
        }
        catch (System.Exception ex)
        {
            this.logger.LogWarning(ex, "Notification image for {NotificationId} could not be decoded - showing it without the image", notification.Id);
            return null;
        }
    }


    public void SetAlarm(Notification notification)
    {
        var pendingIntent = this.GetAlarmPendingIntent(notification);
        var triggerTime = (notification.ScheduleDate!.Value.ToUniversalTime() - DateTime.UtcNow).TotalMilliseconds;
        var androidTriggerTime = JavaSystem.CurrentTimeMillis() + (long)triggerTime;

        // Exact alarms (SCHEDULE_EXACT_ALARM/USE_EXACT_ALARM) are a special access permission on
        // Android 12+ (API 31).  When it isn't granted, SetExactAndAllowWhileIdle throws a
        // SecurityException - which previously meant the scheduled notification silently never
        // fired.  Fall back to an inexact alarm so the notification still delivers (the OS may
        // batch/delay it slightly) instead of being dropped entirely.
        if (!OperatingSystem.IsAndroidVersionAtLeast(31) || this.Alarms.CanScheduleExactAlarms())
        {
            this.Alarms.SetExactAndAllowWhileIdle(AlarmType.RtcWakeup, androidTriggerTime, pendingIntent);
        }
        else
        {
            this.logger.LogWarning(
                "Exact alarm permission is not granted - notification {NotificationId} will be scheduled as an inexact alarm and may be delayed.  Request AccessRequestFlags.TimeSensitivity to prompt the user for exact alarm access.",
                notification.Id
            );
            this.Alarms.SetAndAllowWhileIdle(AlarmType.RtcWakeup, androidTriggerTime, pendingIntent);
        }
    }


    public void CancelAlarm(Notification notification)
    {
        this.Alarms.Cancel(this.GetAlarmPendingIntent(notification));
    }


    protected virtual PendingIntent GetAlarmPendingIntent(Notification notification)
        => this.platform.GetBroadcastPendingIntent<ShinyNotificationBroadcastReceiver>(
            ShinyNotificationBroadcastReceiver.AlarmIntentAction,
            PendingIntentFlags.UpdateCurrent,
            // the request code MUST be unique per notification - Android PendingIntent equality
            // ignores extras, so a shared request code (e.g. 0) makes every scheduled/repeating
            // notification collide on a single PendingIntent: new alarms overwrite earlier ones,
            // Cancel cancels the wrong alarm, and the fired intent carries the wrong notification id.
            notification.Id,
            intent => intent.PutExtra(AndroidNotificationProcessor.IntentNotificationKey, notification.Id)
        );

    
    public AlarmManager Alarms => field ??= this.platform.GetSystemService<AlarmManager>(Context.AlarmService);


    public virtual PendingIntent GetLaunchPendingIntent(AndroidNotification notification)
        => this.CreateLaunchPendingIntent(notification, null);


    /// <summary>
    /// Creates the PendingIntent that opens the launch activity - the notification body when <paramref name="action"/> is null,
    /// otherwise an OpenApp action button, whose identifier reaches INotificationDelegate.OnEntry.
    /// </summary>
    protected virtual PendingIntent CreateLaunchPendingIntent(AndroidNotification notification, ChannelAction? action)
    {
        var flags = notification.LaunchActivityFlags ?? this.Configuration.LaunchActivityFlags;
        var activityType = notification.LaunchActivityType ?? this.Configuration.LaunchActivityType;
        Intent launchIntent;

        if (notification.LaunchActivityType == null && notification.LaunchActivityClassName != null)
        {
            // a stored notification: the Type isn't persisted, its Java class name is
            launchIntent = new Intent();
            launchIntent.SetClassName(this.platform.AppContext!, notification.LaunchActivityClassName);
        }
        else if (activityType == null)
        {
            launchIntent = this.platform!
                .AppContext!
                .PackageManager!
                .GetLaunchIntentForPackage(this.platform!.AppContext.PackageName!)!;
        }
        else
        {
            launchIntent = new Intent(this.platform.AppContext, activityType);
        }
        launchIntent.SetFlags(flags);

        this.PopulateIntent(launchIntent, notification);
        if (action != null)
        {
            launchIntent.PutExtra(AndroidNotificationProcessor.IntentActionKey, action.Identifier);

            // PendingIntent equality ignores extras but not categories - without this, the action shares the body's
            // PendingIntent (same request code, same launch intent) and one overwrites the other's action extra.
            // The intent names its activity explicitly, so the category plays no part in resolving it.
            launchIntent.AddCategory(OpenAppActionCategory + action.Identifier);
        }

        PendingIntent pendingIntent;
        if ((flags & ActivityFlags.ClearTask) != 0)
        {
            pendingIntent = TaskStackBuilder
                .Create(this.platform.AppContext)
                .AddNextIntent(launchIntent)
                .GetPendingIntent(
                    notification.Id,
                    (int)this.platform.GetPendingIntentFlags(PendingIntentFlags.OneShot | PendingIntentFlags.UpdateCurrent)
                )!;
        }
        else
        {
            pendingIntent = PendingIntent.GetActivity(
                this.platform.AppContext!,
                notification.Id,
                launchIntent!,
                // UpdateCurrent - a PendingIntent left over from an earlier notification with the same id would
                // otherwise be handed back with that notification's extras
                this.platform.GetPendingIntentFlags(PendingIntentFlags.OneShot | PendingIntentFlags.UpdateCurrent)
            )!;
        }
        return pendingIntent;
    }
    const string OpenAppActionCategory = "com.shiny.notifications.OPEN_APP_ACTION.";


    public virtual void ApplyChannel(NotificationCompat.Builder builder, Notification notification, Channel channel)
    {
        if (channel == null)
            return;

        builder.SetChannelId(channel.Identifier);
        if (channel.Actions != null)
        {
            foreach (var action in channel.Actions)
            {
                switch (action.ActionType)
                {
                    case ChannelActionType.OpenApp:
                        // a broadcast can't start an activity (Android 12+ blocks notification trampolines),
                        // so this action opens the launch activity directly, like tapping the notification
                        if (notification is AndroidNotification android)
                            builder.AddAction(this.CreateOpenAppAction(android, action));
                        break;

                    case ChannelActionType.TextReply:
                        var textReplyAction = this.CreateTextReply(notification, action);
                        builder.AddAction(textReplyAction);
                        break;

                    case ChannelActionType.None:
                    case ChannelActionType.Destructive:
                        var destAction = this.CreateAction(notification, action);
                        builder.AddAction(destAction);
                        break;

                    default:
                        throw new ArgumentException("Invalid action type");
                }
            }
        }
    }


    protected virtual void PopulateIntent(Intent intent, Notification notification)
    {
        var content = this.serializer.Serialize(notification);
        intent.PutExtra(AndroidNotificationProcessor.IntentNotificationKey, content);
    }


    protected virtual PendingIntent CreateActionIntent(Notification notification, ChannelAction action)
        => this.platform.GetBroadcastPendingIntent<ShinyNotificationBroadcastReceiver>(
            ShinyNotificationBroadcastReceiver.EntryIntentAction,
            PendingIntentFlags.UpdateCurrent,
            notification.Id,
            intent =>
            {
                this.PopulateIntent(intent, notification);
                intent.PutExtra(AndroidNotificationProcessor.IntentActionKey, action.Identifier);

                // PendingIntent equality ignores extras - the category makes each notification/action pair its own
                // PendingIntent, so a new notification can't overwrite the action of one still on screen
                intent.AddCategory(ActionCategory + notification.Id + "." + action.Identifier);
            }
        );
    const string ActionCategory = "com.shiny.notifications.ACTION.";


    protected virtual NotificationCompat.Action CreateAction(Notification notification, ChannelAction action)
    {
        var pendingIntent = this.CreateActionIntent(notification, action);
        var iconId = this.platform.GetResourceIdByName(action.Identifier);
        var nativeAction = new NotificationCompat.Action.Builder(iconId, action.Title, pendingIntent)
            .SetAuthenticationRequired(action.RequiresUnlock)
            .Build();

        return nativeAction;
    }


    protected virtual NotificationCompat.Action CreateOpenAppAction(AndroidNotification notification, ChannelAction action)
    {
        var pendingIntent = this.CreateLaunchPendingIntent(notification, action);
        var iconId = this.platform.GetResourceIdByName(action.Identifier);
        var nativeAction = new NotificationCompat.Action.Builder(iconId, action.Title, pendingIntent)
            .SetAuthenticationRequired(action.RequiresUnlock)
            .Build();

        return nativeAction;
    }


    protected virtual NotificationCompat.Action CreateTextReply(Notification notification, ChannelAction action)
    {
        var pendingIntent = this.CreateActionIntent(notification, action);
        var input = new AndroidX.Core.App.RemoteInput.Builder(AndroidNotificationProcessor.RemoteInputResultKey)
            .SetLabel(action.Title)
            .Build();

        var iconId = this.platform.GetResourceIdByName(action.Identifier);
        var nativeAction = new NotificationCompat.Action.Builder(iconId, action.Title, pendingIntent)
            .SetAllowGeneratedReplies(true)
            .AddRemoteInput(input)
            .SetAuthenticationRequired(action.RequiresUnlock)
            .Build();

        return nativeAction;
    }
}
