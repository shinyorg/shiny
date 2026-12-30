using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using AndroidX.Core.App;
using AndroidX.Core.Content;
using AndroidX.Core.Content.PM;
using AndroidX.Core.Graphics.Drawable;
using Java.Lang;
using Microsoft.Extensions.Logging;
using Shiny.Extensions.Stores;
using Shiny.Extensions.Stores.Repositories;
using Person = AndroidX.Core.App.Person;
using StatusBarNotification = Android.Service.Notification.StatusBarNotification;
using TaskStackBuilder = AndroidX.Core.App.TaskStackBuilder;

namespace Shiny.Notifications;


public class AndroidNotificationManager
{
    public NotificationManagerCompat NativeManager { get; }
    readonly AndroidPlatform platform;
    readonly IChannelManager channelManager;
    readonly ISerializer serializer;
    readonly IRepository? repository;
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
    ) : this(platform, channelManager, serializer, configuration, null, logger)
    {
    }


    /// <param name="repository">Where delivered notifications are remembered (<see cref="StoredDelivery"/>) - null keeps none</param>
    public AndroidNotificationManager(
        AndroidPlatform platform,
        IChannelManager channelManager,
        ISerializer serializer,
        AndroidConfiguration configuration,
        IRepository? repository,
        ILogger<AndroidNotificationManager> logger
    )
    {
        this.platform = platform;
        this.NativeManager = NotificationManagerCompat.From(this.platform.AppContext)!;
        this.channelManager = channelManager;
        this.serializer = serializer;
        this.Configuration = configuration;
        this.repository = repository;
        this.logger = logger;
    }


    /// <summary>
    /// The Android options (group summaries, MessagingStyle)
    /// </summary>
    public AndroidConfiguration Configuration { get; }


    /// <summary>
    /// The framework notification manager, for the calls NotificationManagerCompat doesn't wrap
    /// </summary>
    internal Android.App.NotificationManager SystemManager
        => field ??= this.platform.GetSystemService<Android.App.NotificationManager>(Context.NotificationService);


    public virtual void Send(AndroidNotification notification)
    {
        var channel = this.ResolveChannel(notification);
        var builder = this.CreateNativeBuilder(notification, channel);
        this.Notify(notification, builder.Build()!);
    }


    /// <summary>
    /// The notification's channel - the default one when it has been removed since the notification was scheduled
    /// </summary>
    internal Channel ResolveChannel(Notification notification)
        => this.channelManager.Get(notification.Channel ?? Channel.Default.Identifier)
           ?? this.channelManager.Get(Channel.Default.Identifier)!;


    /// <summary>
    /// The id of the Android channel behind a Shiny channel
    /// </summary>
    internal static string GetNativeChannelId(Channel channel) => ChannelManager.GetNativeId(channel);


    /// <summary>
    /// Shows the notification and brings its group's summary up to date (<see cref="AndroidConfiguration.AutoGroupSummary"/>)
    /// </summary>
    public virtual void Notify(AndroidNotification notification, Android.App.Notification native)
    {
        this.NativeManager.Notify(notification.Tag, notification.Id, native);
        this.StoreDelivery(notification);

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
        var active = this.FindActive(notificationId);
        var group = active?.Notification == null ? null : NotificationCompat.GetGroup(active.Notification);

        if (active == null)
            this.NativeManager.Cancel(notificationId);
        else
            this.NativeManager.Cancel(active.Tag, notificationId);

        this.RemoveDelivery(notificationId);
        if (!group.IsEmpty())
            this.UpdateGroupSummary(group!, null, notificationId, null);
    }


    /// <summary>
    /// Brings a group's summary up to date after one of its notifications left the screen without Shiny removing it
    /// (dismissed by the user)
    /// </summary>
    internal void RefreshGroup(string group, int removedId) => this.UpdateGroupSummary(group, null, removedId, null);


    /// <summary>
    /// The Shiny notification showing under <paramref name="notificationId"/> - any tag but the group summary's
    /// </summary>
    internal StatusBarNotification? FindActive(int notificationId)
        => this.GetActive().FirstOrDefault(x => x.Id == notificationId && IsOwnTag(x.Tag));


    /// <summary>
    /// A notification posted under this tag is a notification, not Shiny's group summary - Shiny notifications may carry
    /// their own tag (<see cref="AndroidNotification.Tag"/>)
    /// </summary>
    static bool IsOwnTag(string? tag) => tag != NotificationGroupSummary.Tag;


    #region Delivered store

    /// <summary>
    /// Remembers a shown notification, so GetDeliveredNotifications, UpdateProgress and OnDismissed have all of it.
    /// <paramref name="inPlaceUpdate"/>: the notification on screen was updated (progress, a conversation reply), so it
    /// keeps its delivery time - a new Send or Present of the same id is a new delivery.
    /// </summary>
    internal void StoreDelivery(AndroidNotification notification, bool inPlaceUpdate = false)
    {
        if (this.repository == null)
            return;

        try
        {
            var existing = inPlaceUpdate ? this.repository.Get<StoredDelivery>(notification.Identifier) : null;
            this.repository.Set(new StoredDelivery
            {
                Identifier = notification.Identifier,
                NotificationJson = this.serializer.Serialize(notification),
                DeliveredAt = existing?.DeliveredAt ?? DateTimeOffset.UtcNow
            });
        }
        catch (System.Exception ex)
        {
            this.logger.LogWarning(ex, "Could not remember delivered notification {NotificationId}", notification.Id);
        }
    }


    internal void RemoveDelivery(int notificationId)
    {
        try
        {
            this.repository?.Remove<StoredDelivery>(notificationId.ToString());
        }
        catch (System.Exception ex)
        {
            this.logger.LogDebug(ex, "Could not remove delivered notification {NotificationId}", notificationId);
        }
    }


    /// <summary>
    /// The notification Shiny remembers delivering under <paramref name="notificationId"/>, or null
    /// </summary>
    internal (AndroidNotification Notification, DateTimeOffset DeliveredAt)? GetDelivery(int notificationId)
    {
        if (this.repository == null)
            return null;

        try
        {
            var stored = this.repository.Get<StoredDelivery>(notificationId.ToString());
            if (stored == null)
                return null;

            var notification = this.serializer.Deserialize<AndroidNotification>(stored.NotificationJson);
            return notification == null ? null : (notification, stored.DeliveredAt);
        }
        catch (System.Exception ex)
        {
            this.logger.LogWarning(ex, "Could not read delivered notification {NotificationId}", notificationId);
            return null;
        }
    }


    /// <summary>
    /// The notifications on screen (not the group summaries), joined with what Shiny remembers delivering - the records of
    /// notifications no longer on screen are pruned. Notifications Shiny did not post come back with only Id, Title,
    /// Message and Channel.
    /// </summary>
    internal IList<DeliveredNotification> GetDelivered()
    {
        var active = this.GetActive()
            .Where(x => IsOwnTag(x.Tag) && x.Notification != null && !NotificationCompat.IsGroupSummary(x.Notification))
            .ToList();

        var list = new List<DeliveredNotification>(active.Count);
        foreach (var sbn in active)
        {
            var stored = this.GetDelivery(sbn.Id);
            if (stored != null)
            {
                list.Add(new DeliveredNotification(stored.Value.Notification, stored.Value.DeliveredAt));
            }
            else
            {
                var extras = sbn.Notification!.Extras;
                var minimal = new Notification
                {
                    Id = sbn.Id,
                    Title = extras?.GetCharSequence(NotificationCompat.ExtraTitle)?.ToString(),
                    Message = extras?.GetCharSequence(NotificationCompat.ExtraText)?.ToString(),
                    Channel = sbn.Notification.ChannelId == null ? null : this.ToShinyChannelId(sbn.Notification.ChannelId)
                };
                list.Add(new DeliveredNotification(minimal, DateTimeOffset.FromUnixTimeMilliseconds(sbn.PostTime)));
            }
        }

        this.PruneDeliveries(active.Select(x => x.Id.ToString()));
        return list;
    }


    void PruneDeliveries(IEnumerable<string> activeIds)
    {
        if (this.repository == null)
            return;

        try
        {
            var keep = new HashSet<string>(activeIds);
            var stale = this.repository
                .GetAll<StoredDelivery>()
                .Where(x => !keep.Contains(x.Identifier))
                .ToList();

            foreach (var record in stale)
                this.repository.Remove<StoredDelivery>(record.Identifier);
        }
        catch (System.Exception ex)
        {
            this.logger.LogDebug(ex, "Could not prune delivered notifications");
        }
    }


    /// <summary>
    /// Forgets every delivered notification (they were all removed from the screen)
    /// </summary>
    internal void ClearDeliveries()
    {
        try
        {
            this.repository?.Clear<StoredDelivery>();
        }
        catch (System.Exception ex)
        {
            this.logger.LogDebug(ex, "Could not clear delivered notifications");
        }
    }


    string ToShinyChannelId(string nativeId)
        => this.channelManager is ChannelManager cm ? cm.GetShinyId(nativeId) : nativeId;

    #endregion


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
                    .Where(x => IsOwnTag(x.Tag) && x.Notification != null && !NotificationCompat.IsGroupSummary(x.Notification))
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
        // the plan's channel comes from a posted notification, so it is already the Android channel id
        var channelId = plan.ChannelId ?? GetNativeChannelId(this.channelManager.Get(Channel.Default.Identifier) ?? Channel.Default);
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


    IList<StatusBarNotification> GetActive()
        => this.NativeManager.ActiveNotifications ?? new List<StatusBarNotification>(0);


    /// <summary>
    /// Adds the user's reply to a communication notification's conversation and shows it again, quietly - Android keeps
    /// a reply spinner on the notification until it is updated. Returns false (nothing changed) when the notification
    /// is no longer on screen or isn't a MessagingStyle notification.
    /// </summary>
    public virtual bool TryAppendReply(int notificationId, string reply)
    {
        try
        {
            var sbn = this.FindActive(notificationId);
            var active = sbn?.Notification;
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

            this.NativeManager.Notify(sbn!.Tag, notificationId, builder.Build()!);
            return true;
        }
        catch (System.Exception ex)
        {
            this.logger.LogWarning(ex, "Could not add the reply to notification {NotificationId}", notificationId);
            return false;
        }
    }


    /// <summary>
    /// Re-posts the notification showing under <paramref name="notificationId"/> with a new progress, quietly. Returns false
    /// when it isn't on screen.
    /// </summary>
    internal bool TryUpdateDisplayedProgress(int notificationId, AndroidProgress progress)
    {
        var sbn = this.FindActive(notificationId);
        var active = sbn?.Notification;
        if (active == null)
            return false;

        // rebuilt from the posted notification, so its image, style, actions and intents are kept as they are
        var builder = new NotificationCompat.Builder(this.platform.AppContext, active);
        builder.SetProgress(progress.Max, progress.Current, progress.Indeterminate);
        builder.SetOnlyAlertOnce(true);

        var native = builder.Build()!;
        // a foreground service's notification has to stay one, or the user can swipe it away
        native.Flags |= active.Flags & (NotificationFlags.ForegroundService | NotificationFlags.OngoingEvent | NotificationFlags.NoClear);
        this.NativeManager.Notify(sbn!.Tag, notificationId, native);
        return true;
    }


    static bool soundOverrideLogged;
    static bool LogOnce(ref bool flag)
    {
        if (flag)
            return false;

        flag = true;
        return true;
    }


    public virtual NotificationCompat.Builder CreateNativeBuilder(AndroidNotification notification, Channel channel)
        => this.CreateNativeBuilder(notification, channel, notification.GetProposedPresentation(NotificationPresentation.Default));


    /// <summary>
    /// Builds the Android notification, as <see cref="INotificationDelegate.OnPresenting"/> decided to present it
    /// </summary>
    public virtual NotificationCompat.Builder CreateNativeBuilder(AndroidNotification notification, Channel channel, NotificationPresentation presentation)
    {
        var builder = new NotificationCompat.Builder(this.platform.AppContext, GetNativeChannelId(channel));
        this.ApplyChannel(builder, notification, channel);

        builder.SetContentTitle(notification.Title);
        builder.SetContentIntent(this.GetContentPendingIntent(notification));
        builder.SetDeleteIntent(this.GetDismissPendingIntent(notification));
        builder.SetSmallIcon(this.platform.GetSmallIconResource(notification.SmallIconResourceName));
        builder.SetAutoCancel(notification.AutoCancel);
        builder.SetOngoing(notification.OnGoing);

        if (!notification.Category.IsEmpty())
            builder.SetCategory(notification.Category);

        if (!notification.Thread.IsEmpty())
            builder.SetGroup(notification.Thread);

        if (!notification.Ticker.IsEmpty())
            builder.SetTicker(notification.Ticker);

        if (!notification.Subtitle.IsEmpty())
            builder.SetSubText(notification.Subtitle);

        this.ApplyPresentation(builder, notification, presentation);
        this.ApplyStyle(builder, notification);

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
            if (notification.Colorized)
                builder.SetColorized(true);
        }
        else if (notification.Colorized)
        {
            this.logger.LogWarning("Notification {NotificationId} is Colorized but has no ColorResourceName - ignored", notification.Id);
        }

        if (notification.Progress != null)
            builder.SetProgress(notification.Progress.Max, notification.Progress.Current, notification.Progress.Indeterminate);

        if (notification.When != null)
            builder.SetWhen(notification.When.Value.ToUnixTimeMilliseconds());

        builder.SetShowWhen(notification.ShowWhen);
        if (notification.UsesChronometer)
        {
            builder.SetUsesChronometer(true);
            if (notification.ChronometerCountDown)
                builder.SetChronometerCountDown(true);
        }

        if (notification.Visibility != null)
            builder.SetVisibility((int)notification.Visibility.Value);

        if (notification.OnlyAlertOnce)
            builder.SetOnlyAlertOnce(true);

        if (!notification.ShortcutId.IsEmpty())
        {
            if (notification.Sender == null)
                builder.SetShortcutId(notification.ShortcutId);
            else
                this.logger.LogWarning("Notification {NotificationId} is a conversation, which publishes its own shortcut - ShortcutId is ignored", notification.Id);
        }

        if (notification.ExpiresAfter != null)
        {
            // a late alarm (device off, doze) shows it for what is left of its time
            var shownAt = notification.ScheduleDate ?? DateTimeOffset.UtcNow;
            var elapsed = DateTimeOffset.UtcNow - shownAt;
            var remaining = elapsed > TimeSpan.Zero ? notification.ExpiresAfter.Value - elapsed : notification.ExpiresAfter.Value;
            builder.SetTimeoutAfter((long)System.Math.Max(1, remaining.TotalMilliseconds));
        }

        if (notification.FullScreenIntent)
            this.ApplyFullScreenIntent(builder, notification);

        return builder;
    }


    /// <summary>
    /// Silences the notification when the presentation has no sound or no banner, and drops the badge when it has none -
    /// a notification with no list presentation is never built (it isn't posted)
    /// </summary>
    protected virtual void ApplyPresentation(NotificationCompat.Builder builder, AndroidNotification notification, NotificationPresentation presentation)
    {
        // the channel owns the sound, so a silent notification is the only per-notification control - and with no
        // sound there is no heads-up either
        if (AndroidNotificationRules.IsSilent(presentation))
            builder.SetSilent(true);

        if (!AndroidNotificationRules.ShowsBadge(presentation))
            builder.SetBadgeIconType(NotificationCompat.BadgeIconNone);

        if (!notification.Sound.IsEmpty() && LogOnce(ref soundOverrideLogged))
            this.logger.LogWarning("Notification.Sound is ignored on Android - since Android 8 the channel owns the sound, so use a channel per sound");
    }


    /// <summary>
    /// The style - a conversation (<see cref="Notification.Sender"/>) wins over an image, which wins over
    /// <see cref="AndroidNotification.InboxLines"/>, which wins over <see cref="AndroidNotification.UseBigTextStyle"/>
    /// </summary>
    protected virtual void ApplyStyle(NotificationCompat.Builder builder, AndroidNotification notification)
    {
        var hasInbox = notification.InboxLines is { Count: > 0 };

        // the image is stored by id when the notification is sent - ImageData isn't persisted, so the file is the only
        // copy and is looked up whatever ImageUri says
        var image = notification.Sender != null ? null : this.LoadImage(notification);
        var choice = AndroidNotificationRules.GetStyle(notification.Sender != null, image != null, hasInbox, notification.UseBigTextStyle);
        if (choice == AndroidStyleChoice.Conversation)
        {
            this.ApplyConversation(builder, notification);
            this.LogIgnoredStyle(notification, notification.HasImage(), hasInbox, notification.UseBigTextStyle, "a conversation (Sender)");
        }
        else if (choice == AndroidStyleChoice.BigPicture)
        {
            var style = new NotificationCompat.BigPictureStyle();
            style.BigPicture(image);
            style.BigLargeIcon((Bitmap?)null);
            builder.SetStyle(style);
            builder.SetLargeIcon(image);
            builder.SetContentText(notification.Message);
            this.LogIgnoredStyle(notification, false, hasInbox, notification.UseBigTextStyle, "the image");
        }
        else if (choice == AndroidStyleChoice.Inbox)
        {
            var style = new NotificationCompat.InboxStyle();
            foreach (var line in notification.InboxLines!)
                style.AddLine(line);

            builder.SetStyle(style);
            builder.SetContentText(notification.Message);
            this.LogIgnoredStyle(notification, false, false, notification.UseBigTextStyle, "InboxLines");
        }
        else if (choice == AndroidStyleChoice.BigText)
        {
            builder.SetStyle(new NotificationCompat.BigTextStyle().BigText(notification.Message));
            builder.SetContentText(notification.Message);
        }
        else
        {
            builder.SetContentText(notification.Message);
        }
    }


    void LogIgnoredStyle(AndroidNotification notification, bool image, bool inbox, bool bigText, string winner)
    {
        var ignored = new List<string>(3);
        if (image)
            ignored.Add("the image");

        if (inbox)
            ignored.Add("InboxLines");

        if (bigText)
            ignored.Add("UseBigTextStyle");

        if (ignored.Count > 0)
            this.logger.LogWarning("Notification {NotificationId} is styled by {Style} - {Ignored} ignored", notification.Id, winner, string.Join(", ", ignored));
    }


    /// <summary>
    /// Adds the full-screen intent when the app is allowed one - otherwise the notification is posted as an ordinary
    /// one (logged)
    /// </summary>
    protected virtual void ApplyFullScreenIntent(NotificationCompat.Builder builder, AndroidNotification notification)
    {
        if (!this.platform.IsInManifest("android.permission.USE_FULL_SCREEN_INTENT"))
        {
            this.logger.LogWarning("Notification {NotificationId} asks for a full-screen intent, but the app does not declare USE_FULL_SCREEN_INTENT - posting it normally", notification.Id);
            return;
        }
        if (!this.CanUseFullScreenIntent())
        {
            this.logger.LogWarning("Notification {NotificationId} asks for a full-screen intent, but the user has not allowed them (AccessRequestFlags.FullScreenIntent) - posting it normally", notification.Id);
            return;
        }

        builder.SetPriority(NotificationCompat.PriorityHigh);
        if (notification.Category.IsEmpty())
            builder.SetCategory(NotificationCompat.CategoryAlarm);

        builder.SetFullScreenIntent(this.CreateFullScreenPendingIntent(notification), true);
    }


    /// <summary>
    /// Android 14+ lets the user revoke full-screen intents; below that a declared permission is enough
    /// </summary>
    internal bool CanUseFullScreenIntent()
        => !OperatingSystem.IsAndroidVersionAtLeast(34) || this.SystemManager.CanUseFullScreenIntent();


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
            var active = this.FindActive(notificationId)?.Notification;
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
    /// Copies or downloads <see cref="Notification.ImageUri"/> / <see cref="Notification.ImageData"/> (and the sender's
    /// avatar) into app storage, where <see cref="CreateNativeBuilder(AndroidNotification, Channel)"/> reads it - also
    /// when an alarm or geofence shows the notification later with no time to download. A resource:// image is a
    /// drawable resource.
    /// </summary>
    public virtual async Task StoreImage(Notification notification)
    {
        await NotificationImages
            .TryStore(notification, this.ImageDirectory, notification.Id.ToString(), this.logger, this.LoadResourceImage)
            .ConfigureAwait(false);

        var avatar = notification.Sender?.AvatarUri;
        if (avatar.IsEmpty())
            NotificationImages.Delete(this.ImageDirectory, AvatarName(notification.Id));
        else
            await NotificationImages.TryStore(avatar!, this.ImageDirectory, AvatarName(notification.Id), this.logger).ConfigureAwait(false);
    }


    /// <summary>
    /// A drawable resource as PNG bytes - the resource:// loader for <see cref="Notification.ImageUri"/>. Null when there
    /// is no such drawable.
    /// </summary>
    protected virtual byte[]? LoadResourceImage(string name)
    {
        // resource names have no extension
        var resourceName = System.IO.Path.GetFileNameWithoutExtension(name);
        var id = this.platform.GetResourceIdByName(resourceName);
        if (id <= 0)
            return null;

        var drawable = ContextCompat.GetDrawable(this.platform.AppContext, id);
        if (drawable == null)
            return null;

        Bitmap? bitmap;
        if (drawable is BitmapDrawable { Bitmap: { } bmp })
        {
            bitmap = bmp;
        }
        else
        {
            // a vector or other drawable is rendered at its own size
            var width = drawable.IntrinsicWidth > 0 ? drawable.IntrinsicWidth : 512;
            var height = drawable.IntrinsicHeight > 0 ? drawable.IntrinsicHeight : 512;
            bitmap = Bitmap.CreateBitmap(width, height, Bitmap.Config.Argb8888!);
            var canvas = new Canvas(bitmap!);
            drawable.SetBounds(0, 0, width, height);
            drawable.Draw(canvas);
        }
        if (bitmap == null)
            return null;

        using var stream = new MemoryStream();
        bitmap.Compress(Bitmap.CompressFormat.Png!, 100, stream);
        return stream.ToArray();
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


    /// <summary>
    /// Sets the AlarmManager alarm for <see cref="Notification.ScheduleDate"/>, as <see cref="AndroidNotification.AlarmMode"/>
    /// and <see cref="AndroidNotification.WakeDevice"/> ask
    /// </summary>
    public void SetAlarm(Notification notification)
    {
        var android = notification as AndroidNotification;
        var mode = android?.AlarmMode ?? AndroidAlarmMode.Auto;
        var type = android?.WakeDevice ?? true ? AlarmType.RtcWakeup : AlarmType.Rtc;

        var pendingIntent = this.GetAlarmPendingIntent(notification);
        var triggerTime = (notification.ScheduleDate!.Value.ToUniversalTime() - DateTime.UtcNow).TotalMilliseconds;
        var androidTriggerTime = JavaSystem.CurrentTimeMillis() + (long)triggerTime;

        // Exact alarms (SCHEDULE_EXACT_ALARM/USE_EXACT_ALARM) are a special access permission on Android 12+ (API 31).
        // Without it the exact calls throw a SecurityException - which previously meant the scheduled notification
        // silently never fired - so exact modes fall back to Auto, which sets an inexact alarm that still delivers
        var canExact = !OperatingSystem.IsAndroidVersionAtLeast(31) || this.Alarms.CanScheduleExactAlarms();
        var request = ToRequest(mode);
        if (AndroidNotificationRules.IsExactFallback(request, canExact))
        {
            this.logger.LogWarning(
                "Notification {NotificationId} asks for a {AlarmMode} alarm, but exact alarm access is not granted - scheduling it as an inexact alarm",
                notification.Id,
                mode
            );
        }
        else if (request == AlarmModeRequest.Auto && !canExact)
        {
            this.logger.LogWarning(
                "Exact alarm permission is not granted - notification {NotificationId} will be scheduled as an inexact alarm and may be delayed.  Request AccessRequestFlags.TimeSensitivity to prompt the user for exact alarm access.",
                notification.Id
            );
        }

        try
        {
            switch (AndroidNotificationRules.GetAlarmCall(request, canExact))
            {
                case AlarmCall.Set:
                    this.Alarms.Set(type, androidTriggerTime, pendingIntent);
                    break;

                case AlarmCall.SetExact:
                    this.Alarms.SetExact(type, androidTriggerTime, pendingIntent);
                    break;

                case AlarmCall.SetExactAndAllowWhileIdle:
                    this.Alarms.SetExactAndAllowWhileIdle(type, androidTriggerTime, pendingIntent);
                    break;

                case AlarmCall.SetAlarmClock:
                    var info = new AlarmManager.AlarmClockInfo(androidTriggerTime, this.GetAlarmClockShowIntent(notification));
                    this.Alarms.SetAlarmClock(info, pendingIntent);
                    break;

                default:
                    this.Alarms.SetAndAllowWhileIdle(type, androidTriggerTime, pendingIntent);
                    break;
            }
        }
        catch (Java.Lang.SecurityException ex)
        {
            // exact alarm access revoked between the check and the call
            this.logger.LogWarning(ex, "Exact alarm refused for notification {NotificationId} - scheduling it as an inexact alarm", notification.Id);
            this.Alarms.SetAndAllowWhileIdle(type, androidTriggerTime, pendingIntent);
        }
    }


    static AlarmModeRequest ToRequest(AndroidAlarmMode mode) => mode switch
    {
        AndroidAlarmMode.Inexact => AlarmModeRequest.Inexact,
        AndroidAlarmMode.InexactAllowWhileIdle => AlarmModeRequest.InexactAllowWhileIdle,
        AndroidAlarmMode.Exact => AlarmModeRequest.Exact,
        AndroidAlarmMode.ExactAllowWhileIdle => AlarmModeRequest.ExactAllowWhileIdle,
        AndroidAlarmMode.AlarmClock => AlarmModeRequest.AlarmClock,
        _ => AlarmModeRequest.Auto
    };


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


    /// <summary>
    /// What tapping an AlarmClock alarm in the status bar opens - the app, without the notification (it isn't a tap on it)
    /// </summary>
    protected virtual PendingIntent? GetAlarmClockShowIntent(Notification notification)
    {
        var context = this.platform.AppContext;
        var launch = context.PackageManager?.GetLaunchIntentForPackage(context.PackageName!);
        if (launch == null)
            return null;

        launch.AddCategory(AlarmClockCategory + notification.Id);
        return PendingIntent.GetActivity(
            context,
            notification.Id,
            launch,
            this.platform.GetPendingIntentFlags(PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable)
        );
    }
    const string AlarmClockCategory = "com.shiny.notifications.ALARM_CLOCK.";


    public AlarmManager Alarms => field ??= this.platform.GetSystemService<AlarmManager>(Context.AlarmService);


    public virtual PendingIntent GetLaunchPendingIntent(AndroidNotification notification)
        => this.CreateLaunchPendingIntent(notification, null);


    /// <summary>
    /// What a tap on the notification body does - opens the app, or with <see cref="AndroidNotification.LaunchAppOnTap"/>
    /// false, tells Shiny's broadcast receiver (OnEntry runs, nothing opens)
    /// </summary>
    protected virtual PendingIntent GetContentPendingIntent(AndroidNotification notification)
    {
        if (notification.LaunchAppOnTap)
            return this.GetLaunchPendingIntent(notification);

        return this.platform.GetBroadcastPendingIntent<ShinyNotificationBroadcastReceiver>(
            ShinyNotificationBroadcastReceiver.EntryIntentAction,
            PendingIntentFlags.UpdateCurrent,
            notification.Id,
            intent =>
            {
                this.PopulateIntent(intent, notification);
                // its own PendingIntent, apart from the action buttons that share the request code
                intent.AddCategory(TapCategory + notification.Id);
            }
        );
    }
    const string TapCategory = "com.shiny.notifications.TAP.";


    /// <summary>
    /// What Android sends when the user swipes the notification away or clears all - Shiny's receiver raises OnDismissed
    /// </summary>
    protected virtual PendingIntent GetDismissPendingIntent(AndroidNotification notification)
        => this.platform.GetBroadcastPendingIntent<ShinyNotificationBroadcastReceiver>(
            ShinyNotificationBroadcastReceiver.DismissIntentAction,
            PendingIntentFlags.UpdateCurrent,
            notification.Id,
            intent =>
            {
                intent.PutExtra(AndroidNotificationProcessor.IntentNotificationIdKey, notification.Id);
                // the whole notification, for when Shiny keeps no delivery record
                this.PopulateIntent(intent, notification);
                intent.AddCategory(DismissCategory + notification.Id);
            }
        );
    const string DismissCategory = "com.shiny.notifications.DISMISS.";


    /// <summary>
    /// The activity a full-screen intent starts - the launch activity without the notification extras (it is not a tap),
    /// with the notification id as <see cref="AndroidNotificationProcessor.IntentFullScreenNotificationIdKey"/>
    /// </summary>
    protected virtual PendingIntent CreateFullScreenPendingIntent(AndroidNotification notification)
    {
        var launchIntent = this.CreateLaunchIntent(notification, out _);
        launchIntent.PutExtra(AndroidNotificationProcessor.IntentFullScreenNotificationIdKey, notification.Id);
        launchIntent.AddCategory(FullScreenCategory + notification.Id);

        return PendingIntent.GetActivity(
            this.platform.AppContext,
            notification.Id,
            launchIntent,
            this.platform.GetPendingIntentFlags(PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable)
        )!;
    }
    const string FullScreenCategory = "com.shiny.notifications.FULL_SCREEN.";


    Intent CreateLaunchIntent(AndroidNotification notification, out ActivityFlags flags)
    {
        flags = notification.LaunchActivityFlags ?? this.Configuration.LaunchActivityFlags;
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
        return launchIntent;
    }


    /// <summary>
    /// Creates the PendingIntent that opens the launch activity - the notification body when <paramref name="action"/> is null,
    /// otherwise an OpenApp action button, whose identifier reaches INotificationDelegate.OnEntry.
    /// </summary>
    protected virtual PendingIntent CreateLaunchPendingIntent(AndroidNotification notification, ChannelAction? action)
    {
        var launchIntent = this.CreateLaunchIntent(notification, out var flags);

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
                .Create(this.platform.AppContext)!
                .AddNextIntent(launchIntent)!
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

        builder.SetChannelId(GetNativeChannelId(channel));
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


    /// <summary>
    /// The action's icon - the drawable named by <see cref="ChannelAction.Icon"/>, else one named like its identifier
    /// (0, no icon, when neither exists)
    /// </summary>
    protected virtual int GetActionIcon(ChannelAction action)
    {
        if (!action.Icon.IsEmpty())
        {
            var id = this.platform.GetResourceIdByName(action.Icon!);
            if (id > 0)
                return id;

            this.logger.LogWarning("Action icon drawable {Icon} of action {Action} not found", action.Icon, action.Identifier);
        }
        return this.platform.GetResourceIdByName(action.Identifier);
    }


    protected virtual NotificationCompat.Action CreateAction(Notification notification, ChannelAction action)
    {
        var pendingIntent = this.CreateActionIntent(notification, action);
        var actionBuilder = new NotificationCompat.Action.Builder(this.GetActionIcon(action), action.Title, pendingIntent);
        actionBuilder.SetAuthenticationRequired(action.RequiresUnlock);
        var nativeAction = actionBuilder.Build()!;

        return nativeAction;
    }


    protected virtual NotificationCompat.Action CreateOpenAppAction(AndroidNotification notification, ChannelAction action)
    {
        var pendingIntent = this.CreateLaunchPendingIntent(notification, action);
        var actionBuilder = new NotificationCompat.Action.Builder(this.GetActionIcon(action), action.Title, pendingIntent);
        actionBuilder.SetAuthenticationRequired(action.RequiresUnlock);
        var nativeAction = actionBuilder.Build()!;

        return nativeAction;
    }


    protected virtual NotificationCompat.Action CreateTextReply(Notification notification, ChannelAction action)
    {
        var pendingIntent = this.CreateActionIntent(notification, action);
        var inputBuilder = new AndroidX.Core.App.RemoteInput.Builder(AndroidNotificationProcessor.RemoteInputResultKey);
        inputBuilder.SetLabel(action.TextInputPlaceholder.IsEmpty() ? action.Title : action.TextInputPlaceholder);

        var hasChoices = action.ReplyChoices is { Count: > 0 };
        if (hasChoices)
            inputBuilder.SetChoices(action.ReplyChoices!.Select(x => (Java.Lang.ICharSequence)new Java.Lang.String(x)).ToArray());

        if (!action.AllowFreeFormInput)
        {
            if (hasChoices)
                inputBuilder.SetAllowFreeFormInput(false);
            else
                this.logger.LogWarning("Text reply action {Action} disallows free-form input but has no ReplyChoices - allowing typed replies", action.Identifier);
        }

        var actionBuilder = new NotificationCompat.Action.Builder(this.GetActionIcon(action), action.Title, pendingIntent);
        actionBuilder.SetAllowGeneratedReplies(true);
        actionBuilder.AddRemoteInput(inputBuilder.Build()!);
        actionBuilder.SetAuthenticationRequired(action.RequiresUnlock);
        var nativeAction = actionBuilder.Build()!;

        return nativeAction;
    }
}
