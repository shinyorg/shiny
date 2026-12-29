using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shiny.Extensions.Stores;
using Shiny.Extensions.Stores.Repositories;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace Shiny.Notifications;


public class NotificationManager(
    IChannelManager channelManager,
    IRepository repository,
    [FromKeyedServices(StoreKeys.Default)] IKeyValueStore settings,
    ILogger<NotificationManager> logger,
    IPlatform platform,
    IServiceProvider services,
    ISerializer serializer
) : INotificationManager, IShinyStartupTask
{
    // Windows has no repeating toast, so a repeating notification is scheduled this many occurrences ahead
    // and topped up each time the app starts
    internal const int RepeatOccurrences = 30;
    const string ToastGroup = "shiny";
    internal const string LastAccessStateKey = "Shiny.Notifications.LastAccessState";

    // toasts can't load remote images without package identity, so the image is stored locally and referenced by file:///
    string ImageDirectory => System.IO.Path.Combine(platform.AppData.FullName, "shiny-notification-images");

    // toasts shown by this process, held so their Dismissed event stays subscribed until the toast is dismissed
    readonly ConcurrentDictionary<string, ToastNotification> shown = new();

    string? aumid;
    ToastNotifier? notifier;
    ToastNotifier Notifier
    {
        get
        {
            if (this.notifier == null)
            {
                try
                {
                    _ = Windows.Storage.ApplicationData.Current.LocalSettings;
                    this.notifier = ToastNotificationManager.CreateToastNotifier();
                }
                catch (InvalidOperationException)
                {
                    // Unpackaged app – no package identity, so CreateToastNotifier()
                    // would throw. Fall back to the AUMID-based overload.
                    this.aumid = AppDomain.CurrentDomain.FriendlyName;
                    this.notifier = ToastNotificationManager.CreateToastNotifier(this.aumid);
                }
            }
            return this.notifier;
        }
    }


    /// <summary>
    /// Always null on Windows - Shiny does not handle toast activation here.
    /// </summary>
    public NotificationResponse? LaunchResponse => null;


    public void AddChannel(Channel channel) => channelManager.Add(channel);
    public void RemoveChannel(string channelId) => channelManager.Remove(channelId);
    public void ClearChannels() => channelManager.Clear();
    public Channel? GetChannel(string channelId) => channelManager.Get(channelId);
    public IList<Channel> GetChannels() => channelManager.GetAll();


    public Task<AccessState> GetCurrentAccess(AccessRequestFlags flags = AccessRequestFlags.Notification)
    {
        try
        {
            var setting = this.Notifier.Setting;
            return Task.FromResult(setting switch
            {
                NotificationSetting.Enabled => AccessState.Available,
                NotificationSetting.DisabledForApplication => AccessState.Denied,
                NotificationSetting.DisabledForUser => AccessState.Denied,
                NotificationSetting.DisabledByGroupPolicy => AccessState.Restricted,
                NotificationSetting.DisabledByManifest => AccessState.NotSupported,
                _ => AccessState.Unknown
            });
        }
        catch (Exception ex)
        {
            // Unpackaged apps have no package identity, so ToastNotifier.Setting throws
            // ELEMENT_NOT_FOUND (0x80070490). Toasts still work in that scenario once the
            // AUMID is registered, so assume access is available rather than reporting a
            // failure that would block the app from sending notifications.
            logger.LogDebug(ex, "Unable to read notifier setting - assuming notifications are available (likely an unpackaged app)");
            return Task.FromResult(AccessState.Available);
        }
    }


    public Task<AccessState> RequestAccess(AccessRequestFlags flags = AccessRequestFlags.Notification)
        => this.GetCurrentAccess(flags);


    public Task<Notification>? GetNotification(int notificationId)
    {
        // a delivered one-shot is no longer pending (as GetPendingNotifications reports)
        this.RemoveDelivered();
        return Task.FromResult(repository.Get<Notification>(notificationId.ToString())!);
    }


    public void Start()
    {
        try
        {
            this.RemoveDelivered();
            var repeating = repository
                .GetAll<Notification>()
                .Where(x => x.RepeatInterval != null)
                .ToList();

            foreach (var notification in repeating)
            {
                var channel = notification.Channel.IsEmpty()
                    ? Channel.Default
                    : channelManager.Get(notification.Channel!) ?? Channel.Default;

                this.ScheduleRepeating(notification, channel);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to top up repeating notifications");
        }
        this.PruneImages();
        _ = this.CheckAccessChanged();
    }


    // Windows has no broadcast for a change to the app's notification setting, so it is compared once per start
    async Task CheckAccessChanged()
    {
        try
        {
            var state = await this.GetCurrentAccess().ConfigureAwait(false);
            var current = state.ToString();
            var last = settings.Get<string>(LastAccessStateKey);
            settings.Set(LastAccessStateKey, current);

            if (last != null && last != current)
                await services.RunDelegates<INotificationDelegate>(x => x.OnAccessChanged(state), logger).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to check for a notification access change");
        }
    }


    IReadOnlyList<ToastNotification> GetHistory()
    {
        _ = this.Notifier; // sets the AUMID of an unpackaged app
        var history = this.aumid != null
            ? ToastNotificationManager.History.GetHistory(this.aumid)
            : ToastNotificationManager.History.GetHistory();

        return history.Where(x => x.Group == ToastGroup).ToList();
    }


    // a delivered toast keeps its image while it is in the action center - once it is gone from there (and the
    // notification isn't pending), so is the reason to keep the file
    void PruneImages()
    {
        try
        {
            var keep = this.GetHistory()
                .Select(x => x.Tag)
                .Concat(repository.GetAll<Notification>().Select(x => x.Id.ToString()))
                .ToList();

            NotificationImages.DeleteExcept(this.ImageDirectory, keep);
        }
        catch (Exception ex)
        {
            // without the history nothing is known to be unused - keep every image
            logger.LogDebug(ex, "Failed to prune notification images");
        }
    }


    public Task<IList<Notification>> GetPendingNotifications()
    {
        this.RemoveDelivered();
        IList<Notification> list = repository.GetAll<Notification>().ToList();
        return Task.FromResult(list);
    }


    public Task<IList<DeliveredNotification>> GetDeliveredNotifications()
    {
        this.RemoveDelivered();
        IList<DeliveredNotification> list = new List<DeliveredNotification>();

        try
        {
            var tags = this.GetHistory()
                .GroupBy(x => x.Tag)
                .ToDictionary(x => x.Key, x => x.First());

            // records of toasts that left the action center are no longer needed
            var stale = repository
                .GetAll<StoredDelivery>()
                .Where(x => !tags.ContainsKey(x.Identifier))
                .ToList();

            foreach (var record in stale)
                repository.Remove<StoredDelivery>(record.Identifier);

            foreach (var pair in tags)
                list.Add(this.ToDelivered(pair.Key, pair.Value));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to read the toast history");
        }
        return Task.FromResult(list);
    }


    DeliveredNotification ToDelivered(string tag, ToastNotification toast)
    {
        var record = repository.Get<StoredDelivery>(tag);
        var stored = record == null ? null : this.TryDeserialize(record.NotificationJson);
        if (stored != null)
            return new DeliveredNotification(stored, record!.DeliveredAt);

        // a repeating notification's occurrence - its delivery time isn't kept by Windows
        var pending = repository.Get<Notification>(tag);
        if (pending != null)
            return new DeliveredNotification(pending, pending.ScheduleDate ?? DateTimeOffset.UtcNow);

        // not one Shiny knows about any more - read what it can from the toast itself
        var texts = toast.Content
            .GetElementsByTagName("text")
            .Select(x => x.InnerText)
            .ToList();

        var minimal = new Notification
        {
            Id = Int32.TryParse(tag, out var id) ? id : 0,
            Title = texts.Count > 1 ? texts[0] : null,
            Message = texts.Count > 1 ? texts[texts.Count - 1] : texts.FirstOrDefault()
        };
        return new DeliveredNotification(minimal, DateTimeOffset.UtcNow);
    }


    Notification? TryDeserialize(string json)
    {
        try
        {
            return serializer.Deserialize<Notification>(json);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to read a stored delivered notification");
            return null;
        }
    }


    void StoreDelivery(Notification notification, DateTimeOffset deliveredAt)
    {
        try
        {
            repository.Set(new StoredDelivery
            {
                Identifier = notification.Id.ToString(),
                NotificationJson = serializer.Serialize(notification),
                DeliveredAt = deliveredAt
            });
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to record delivered notification {Id}", notification.Id);
        }
    }


    // Windows shows a scheduled toast without telling the app, so a one-shot notification whose time has passed has
    // been delivered - it is no longer pending (its image stays: the toast in the action center still points at it)
    void RemoveDelivered()
    {
        var now = DateTimeOffset.UtcNow;
        var delivered = repository
            .GetAll<Notification>()
            .Where(x => x.RepeatInterval == null && x.ScheduleDate != null && x.ScheduleDate.Value <= now)
            .ToList();

        foreach (var notification in delivered)
        {
            this.StoreDelivery(notification, notification.ScheduleDate!.Value);
            repository.Remove<Notification>(notification.Id.ToString());
        }
    }


    public async Task Send(Notification notification)
    {
        notification.AssertValid();

        if (notification.Geofence != null)
            throw new NotSupportedException("Geofence notifications are not supported on Windows");

        if (notification.Id == 0)
            notification.Id = settings.IncrementValue("NotificationId");

        var channel = Channel.Default;
        if (!notification.Channel.IsEmpty())
        {
            channel = channelManager.Get(notification.Channel!)
                ?? throw new InvalidOperationException($"Channel '{notification.Channel}' does not exist");
        }

        await NotificationImages
            .TryStore(notification, this.ImageDirectory, notification.Id.ToString(), logger, LoadResource)
            .ConfigureAwait(false);

        var tag = notification.Id.ToString();

        // a notification sent again with the same id replaces what was scheduled for it
        this.RemoveScheduled(tag);

        // only what is still to come is pending - a toast shown now is not
        if (notification.ScheduleDate != null || notification.RepeatInterval != null)
            repository.Set(notification);
        else
            repository.Remove<Notification>(tag);

        if (notification.ScheduleDate != null)
        {
            // scheduled toasts are shown by Windows without the app - only the notification's own presentation applies
            var presentation = notification.GetProposedPresentation(NotificationPresentation.Default);
            if (IsHidden(presentation))
            {
                logger.LogDebug("Scheduled notification {Id} has a hidden presentation - nothing is scheduled", notification.Id);
                return;
            }

            var doc = this.BuildDocument(notification, channel, presentation);
            var toast = new ScheduledToastNotification(doc, notification.ScheduleDate.Value)
            {
                Id = tag,
                Tag = tag,
                Group = ToastGroup,
                SuppressPopup = !presentation.HasFlag(NotificationPresentation.Banner)
            };
            if (notification.ExpiresAfter != null)
                toast.ExpirationTime = notification.ScheduleDate.Value.Add(notification.ExpiresAfter.Value);

            this.Notifier.AddToSchedule(toast);
        }
        else if (notification.RepeatInterval != null)
        {
            this.ScheduleRepeating(notification, channel);
        }
        else
        {
            await this.Show(notification, channel).ConfigureAwait(false);
        }
    }


    async Task Show(Notification notification, Channel channel)
    {
        var delegates = services.GetServices<INotificationDelegate>().ToList();
        var proposed = notification.GetProposedPresentation(NotificationPresentation.Default);
        var presentation = await delegates
            .ResolvePresentation(notification, proposed, logger)
            .ConfigureAwait(false);

        if (IsHidden(presentation))
        {
            logger.LogDebug("Notification {Id} hidden by OnPresenting", notification.Id);
        }
        else
        {
            var tag = notification.Id.ToString();
            var doc = this.BuildDocument(notification, channel, presentation);
            var toast = new ToastNotification(doc)
            {
                Tag = tag,
                Group = ToastGroup,
                SuppressPopup = !presentation.HasFlag(NotificationPresentation.Banner)
            };
            if (notification.ExpiresAfter != null)
                toast.ExpirationTime = DateTimeOffset.Now.Add(notification.ExpiresAfter.Value);

            toast.Dismissed += (sender, args) => this.OnToastDismissed(tag, sender, args.Reason, notification);
            toast.Failed += (sender, _) => this.Release(tag, sender);
            // a click raises Activated, not Dismissed - the toast is done with either way
            toast.Activated += (sender, _) => this.Release(tag, sender);

            this.shown[tag] = toast;
            this.StoreDelivery(notification, DateTimeOffset.UtcNow);
            this.Notifier.Show(toast);
        }

        await delegates.RunDelegates(x => x.OnReceived(notification), logger).ConfigureAwait(false);
    }


    void OnToastDismissed(string tag, ToastNotification toast, ToastDismissalReason reason, Notification notification)
    {
        this.Release(tag, toast);

        // TimedOut moves the toast to the action center and ApplicationHidden is the app removing it - neither is the user
        if (reason == ToastDismissalReason.UserCanceled)
            _ = services.RunDelegates<INotificationDelegate>(x => x.OnDismissed(notification), logger);
    }


    void Release(string tag, ToastNotification toast)
    {
        // only forget it while it is the toast on record - the same id may have been sent again since
        if (this.shown.TryGetValue(tag, out var current) && ReferenceEquals(current, toast))
            this.shown.TryRemove(tag, out _);
    }


    // Windows cannot show a toast in the banner alone, so it is only hidden when neither the banner nor the list is wanted
    static bool IsHidden(NotificationPresentation presentation)
        => (presentation & (NotificationPresentation.Banner | NotificationPresentation.List)) == 0;


    static byte[]? LoadResource(string name)
    {
        var path = System.IO.Path.Combine(AppContext.BaseDirectory, name);
        return File.Exists(path) ? File.ReadAllBytes(path) : null;
    }


    XmlDocument BuildDocument(Notification notification, Channel channel, NotificationPresentation presentation)
    {
        var doc = new XmlDocument();
        doc.LoadXml(this.BuildToastXml(notification, channel));

        if (!presentation.HasFlag(NotificationPresentation.Sound))
            SetSilent(doc);

        return doc;
    }


    static void SetSilent(XmlDocument doc)
    {
        var existing = doc.GetElementsByTagName("audio").ToList();
        foreach (var node in existing)
            node.ParentNode?.RemoveChild(node);

        var audio = doc.CreateElement("audio");
        audio.SetAttribute("silent", "true");
        doc.DocumentElement.AppendChild(audio);
    }


    void ScheduleRepeating(Notification notification, Channel channel)
    {
        var tag = notification.Id.ToString();
        this.RemoveScheduled(tag);

        var trigger = notification.RepeatInterval!;

        // Windows rejects a scheduled toast less than a minute after the previous one
        var interval = trigger.Interval;
        if (interval != null && interval.Value < TimeSpan.FromMinutes(1))
        {
            trigger = new IntervalTrigger
            {
                Interval = TimeSpan.FromMinutes(1),
                StartAt = trigger.StartAt,
                EndAt = trigger.EndAt,
                TimeProvider = trigger.TimeProvider
            };
        }

        var occurrences = trigger.GetExpandedOccurrences(RepeatOccurrences);
        if (occurrences.Count == 0)
        {
            // the trigger has ended - the notification is finished
            logger.LogDebug("Repeating notification {Id} has no occurrences left - removing it", notification.Id);
            repository.Remove<Notification>(tag);
            if (!this.IsInHistory(tag))
                NotificationImages.Delete(this.ImageDirectory, tag);
            return;
        }

        var presentation = notification.GetProposedPresentation(NotificationPresentation.Default);
        if (IsHidden(presentation))
        {
            logger.LogDebug("Repeating notification {Id} has a hidden presentation - nothing is scheduled", notification.Id);
            return;
        }

        var doc = this.BuildDocument(notification, channel, presentation);
        for (var i = 0; i < occurrences.Count; i++)
        {
            var toast = new ScheduledToastNotification(doc, occurrences[i])
            {
                Id = $"{tag}_{i}",
                Tag = tag,
                Group = ToastGroup,
                SuppressPopup = !presentation.HasFlag(NotificationPresentation.Banner)
            };
            if (notification.ExpiresAfter != null)
                toast.ExpirationTime = occurrences[i].Add(notification.ExpiresAfter.Value);

            this.Notifier.AddToSchedule(toast);
        }
    }


    bool IsInHistory(string tag)
    {
        try
        {
            return this.GetHistory().Any(x => x.Tag == tag);
        }
        catch
        {
            // unknown - keep the image
            return true;
        }
    }


    void RemoveScheduled(string tag)
    {
        var scheduled = this.Notifier
            .GetScheduledToastNotifications()
            .Where(x => x.Tag == tag)
            .ToList();

        foreach (var toast in scheduled)
            this.Notifier.RemoveFromSchedule(toast);
    }


    void RemoveFromHistory(string tag)
    {
        if (this.aumid != null)
            ToastNotificationManager.History.Remove(tag, ToastGroup, this.aumid);
        else
            ToastNotificationManager.History.Remove(tag, ToastGroup);

        this.shown.TryRemove(tag, out _);
        repository.Remove<StoredDelivery>(tag);
    }


    public Task Cancel(int id)
    {
        var tag = id.ToString();

        try
        {
            this.RemoveScheduled(tag);
            _ = this.Notifier; // sets the AUMID of an unpackaged app
            this.RemoveFromHistory(tag);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to cancel notification {Id}", id);
        }

        repository.Remove<Notification>(tag);
        repository.Remove<StoredDelivery>(tag);
        NotificationImages.Delete(this.ImageDirectory, tag);
        return Task.CompletedTask;
    }


    public Task Cancel(int id, CancelScope scope)
    {
        if (scope == CancelScope.All)
            return this.Cancel(id);

        var tag = id.ToString();
        try
        {
            if (scope == CancelScope.DisplayedOnly)
            {
                // a repeating schedule carries on
                _ = this.Notifier;
                this.RemoveFromHistory(tag);
            }
            else
            {
                this.RemoveScheduled(tag);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to cancel notification {Id} (scope: {Scope})", id, scope);
        }

        if (scope == CancelScope.Pending)
            repository.Remove<Notification>(tag);

        return Task.CompletedTask;
    }


    public Task Cancel(CancelScope scope = CancelScope.All)
    {
        try
        {
            if (scope == CancelScope.All || scope == CancelScope.Pending)
            {
                foreach (var st in this.Notifier.GetScheduledToastNotifications())
                    this.Notifier.RemoveFromSchedule(st);
            }

            if (scope == CancelScope.All || scope == CancelScope.DisplayedOnly)
            {
                if (this.aumid != null)
                    ToastNotificationManager.History.Clear(this.aumid);
                else
                    ToastNotificationManager.History.Clear();

                this.shown.Clear();
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to cancel notifications (scope: {Scope})", scope);
        }

        if (scope == CancelScope.All || scope == CancelScope.Pending)
            repository.Clear<Notification>();

        if (scope == CancelScope.All || scope == CancelScope.DisplayedOnly)
            repository.Clear<StoredDelivery>();

        if (scope == CancelScope.All)
        {
            try
            {
                if (Directory.Exists(this.ImageDirectory))
                    Directory.Delete(this.ImageDirectory, true);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Failed to remove notification images");
            }
        }

        return Task.CompletedTask;
    }


    public async Task<bool> OpenSettings(string? channelId = null)
    {
        // Windows has no per-channel settings page - channels are Shiny's own
        try
        {
            var uri = new Uri("ms-settings:notifications");
            return await Windows.System.Launcher.LaunchUriAsync(uri);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to open the notification settings");
            return false;
        }
    }


    protected virtual string BuildToastXml(Notification notification, Channel channel)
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

        // looked up by id whatever the source - ImageData isn't persisted, so a repeating top-up only has the file
        var image = NotificationImages.Find(this.ImageDirectory, notification.Id.ToString());
        if (image != null)
            sb.Append($"<image placement=\"hero\" src=\"{Escape(new Uri(image).AbsoluteUri)}\" />");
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
