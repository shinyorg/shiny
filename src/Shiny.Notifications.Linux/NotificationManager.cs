using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shiny.Notifications.Freedesktop;
using Tmds.DBus.Protocol;

namespace Shiny.Notifications;


public class NotificationManager(
    IServiceProvider services,
    IChannelManager channelManager,
    ILogger<NotificationManager> logger
) : INotificationManager, IShinyStartupTask, IAsyncDisposable
{
    // In-memory persistence. Linux desktop notifications via freedesktop don't have a concept
    // of persistent scheduled notifications anyway — they live for the duration of the process.
    readonly ConcurrentDictionary<int, Notification> pending = new();

    // Maps the freedesktop daemon-assigned id (uint) to the Shiny notification on screen, until the daemon reports it closed
    readonly ConcurrentDictionary<uint, DisplayedNotification> displayed = new();

    // Next fire time for each repeating notification. Held here rather than recalculated on every
    // scheduler tick - a fresh calculation always lands in the future, so it would never come due.
    readonly ConcurrentDictionary<int, DateTimeOffset> nextFire = new();

    readonly SemaphoreSlim connectGate = new(1, 1);
    int nextId;
    DBusConnection? connection;
    Timer? scheduler;
    bool disposed;

    // freedesktop's NotificationClosed reasons
    internal const uint ClosedReasonExpired = 1;
    internal const uint ClosedReasonDismissed = 2;


    sealed class DisplayedNotification(Notification notification, DateTimeOffset deliveredAt)
    {
        public Notification Notification { get; } = notification;
        public DateTimeOffset DeliveredAt { get; } = deliveredAt;

        // set by ActionInvoked - daemons such as GNOME Shell follow a click with NotificationClosed reason 2,
        // which is not the user dismissing it
        public volatile bool Invoked;
    }


    /// <summary>
    /// Always null on Linux - a freedesktop notification can't start the process.
    /// </summary>
    public NotificationResponse? LaunchResponse => null;


    /// <summary>
    /// Always false on Linux - there is no standard notification settings page for desktop environments.
    /// </summary>
    public Task<bool> OpenSettings(string? channelId = null) => Task.FromResult(false);


    string ImageDirectory
    {
        get
        {
            var platform = services.GetService<IPlatform>();
            var root = platform?.Cache.FullName ?? Path.Combine(Path.GetTempPath(), AppDomain.CurrentDomain.FriendlyName);
            return Path.Combine(root, "shiny-notification-images");
        }
    }


    public void Start()
    {
        // nothing is displayed or pending in a new process - images from the last one are no longer used
        this.DeleteUnusedImages();
        _ = this.EnsureConnectionAsync();
        this.scheduler = new Timer(_ => _ = this.RunScheduledAsync(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30));
    }


    public void AddChannel(Channel channel) => channelManager.Add(channel);
    public void RemoveChannel(string channelId) => channelManager.Remove(channelId);
    public void ClearChannels() => channelManager.Clear();
    public Channel? GetChannel(string channelId) => channelManager.Get(channelId);
    public IList<Channel> GetChannels() => channelManager.GetAll();


    public async Task<AccessState> GetCurrentAccess(AccessRequestFlags flags = AccessRequestFlags.Notification)
    {
        try
        {
            var conn = await this.EnsureConnectionAsync().ConfigureAwait(false);
            var writer = conn.GetMessageWriter();
            writer.WriteMethodCallHeader(
                destination: FreedesktopConstants.Service,
                path: FreedesktopConstants.ObjectPath,
                @interface: FreedesktopConstants.Interface,
                member: "GetCapabilities"
            );
            var msg = writer.CreateMessage();
            await conn.CallMethodAsync(msg).ConfigureAwait(false);
            return AccessState.Available;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "freedesktop notifications daemon not reachable");
            return AccessState.NotSupported;
        }
    }


    public Task<AccessState> RequestAccess(AccessRequestFlags flags = AccessRequestFlags.Notification)
        => this.GetCurrentAccess(flags);


    public Task<Notification>? GetNotification(int notificationId)
        => Task.FromResult(this.pending.TryGetValue(notificationId, out var n) ? n : null!);


    public Task<IList<Notification>> GetPendingNotifications()
    {
        IList<Notification> list = this.pending.Values.ToList();
        return Task.FromResult(list);
    }


    public Task<IList<DeliveredNotification>> GetDeliveredNotifications()
    {
        IList<DeliveredNotification> list = this.displayed
            .Values
            .Select(x => new DeliveredNotification(x.Notification, x.DeliveredAt))
            .OrderBy(x => x.DeliveredAt)
            .ToList();

        return Task.FromResult(list);
    }


    public async Task Send(Notification notification)
    {
        notification.AssertValid();

        if (notification.Geofence != null)
            throw new NotSupportedException("Geofence notifications are not supported on Linux");

        if (notification.Id == 0)
            notification.Id = Interlocked.Increment(ref this.nextId);

        var channel = Channel.Default;
        if (!notification.Channel.IsEmpty())
        {
            channel = channelManager.Get(notification.Channel!)
                ?? throw new InvalidOperationException($"Channel '{notification.Channel}' does not exist");
        }

        // resource:// has no loader on Linux - TryStore logs it and sends without the image
        await NotificationImages
            .TryStore(notification, this.ImageDirectory, notification.Id.ToString(), logger)
            .ConfigureAwait(false);

        if (notification.ScheduleDate == null && notification.RepeatInterval == null)
        {
            this.pending.TryRemove(notification.Id, out _);
            this.nextFire.TryRemove(notification.Id, out _);
            await this.SendNativeAsync(notification, channel).ConfigureAwait(false);
        }
        else if (notification.RepeatInterval == null)
        {
            this.nextFire.TryRemove(notification.Id, out _);
            this.pending[notification.Id] = notification;
        }
        else
        {
            // StartAt anchors the first fire
            var next = GetNextFire(notification.RepeatInterval);
            if (next == null)
            {
                logger.LogWarning("Repeating notification {Id} has no occurrence before its EndAt - nothing is scheduled", notification.Id);
                this.Forget(notification.Id);
                return;
            }
            this.nextFire[notification.Id] = next.Value;
            this.pending[notification.Id] = notification;
        }
    }


    // removes a notification from pending, deleting its image unless it is still on screen
    void Forget(int id)
    {
        this.pending.TryRemove(id, out _);
        this.nextFire.TryRemove(id, out _);
        this.DeleteImageIfUnused(id);
    }


    void DeleteUnusedImages() => NotificationImages.DeleteExcept(
        this.ImageDirectory,
        this.pending.Keys
            .Concat(this.displayed.Values.Select(x => x.Notification.Id))
            .Select(x => x.ToString())
    );


    void DeleteImageIfUnused(int id)
    {
        var used = this.pending.ContainsKey(id) || this.displayed.Values.Any(x => x.Notification.Id == id);
        if (!used)
            NotificationImages.Delete(this.ImageDirectory, id.ToString());
    }


    public Task Cancel(int id) => this.Cancel(id, CancelScope.All);


    public Task Cancel(int id, CancelScope scope)
    {
        if (scope == CancelScope.All || scope == CancelScope.DisplayedOnly)
        {
            var nativeIds = this.displayed
                .Where(kv => kv.Value.Notification.Id == id)
                .Select(kv => kv.Key)
                .ToList();

            foreach (var nativeId in nativeIds)
            {
                // forgotten now rather than when the daemon reports it closed, so it isn't reported delivered meanwhile
                this.displayed.TryRemove(nativeId, out _);
                _ = this.CloseNativeAsync(nativeId);
            }
        }

        if (scope == CancelScope.All || scope == CancelScope.Pending)
        {
            this.pending.TryRemove(id, out _);
            this.nextFire.TryRemove(id, out _);
        }

        this.DeleteImageIfUnused(id);
        return Task.CompletedTask;
    }


    public Task Cancel(CancelScope scope = CancelScope.All)
    {
        if (scope == CancelScope.All || scope == CancelScope.DisplayedOnly)
        {
            foreach (var nativeId in this.displayed.Keys.ToList())
            {
                this.displayed.TryRemove(nativeId, out _);
                _ = this.CloseNativeAsync(nativeId);
            }
        }

        if (scope == CancelScope.All || scope == CancelScope.Pending)
        {
            this.pending.Clear();
            this.nextFire.Clear();
        }

        this.DeleteUnusedImages();
        return Task.CompletedTask;
    }


    public ValueTask DisposeAsync()
    {
        this.disposed = true;
        this.scheduler?.Dispose();
        this.connection?.Dispose();
        this.connection = null;
        return ValueTask.CompletedTask;
    }


    // OnPresenting, then the native Notify, then OnReceived. A hidden notification skips Notify but is still received;
    // one the daemon refused is not
    async Task SendNativeAsync(Notification notification, Channel channel)
    {
        var delegates = services.GetServices<INotificationDelegate>().ToList();
        var proposed = notification.GetProposedPresentation(NotificationPresentation.Default);
        var presentation = await delegates
            .ResolvePresentation(notification, proposed, logger)
            .ConfigureAwait(false);

        // freedesktop can't separate the popup from the notification list - without either it is not shown
        var hidden = (presentation & (NotificationPresentation.Banner | NotificationPresentation.List)) == 0;
        if (hidden)
            logger.LogDebug("Notification {Id} hidden by its presentation", notification.Id);
        else if (!await this.NotifyAsync(notification, channel, presentation).ConfigureAwait(false))
            return;

        await delegates.RunDelegates(x => x.OnReceived(notification), logger).ConfigureAwait(false);
    }


    async Task<bool> NotifyAsync(Notification notification, Channel channel, NotificationPresentation presentation)
    {
        try
        {
            var conn = await this.EnsureConnectionAsync().ConfigureAwait(false);

            var writer = conn.GetMessageWriter();
            writer.WriteMethodCallHeader(
                destination: FreedesktopConstants.Service,
                path: FreedesktopConstants.ObjectPath,
                @interface: FreedesktopConstants.Interface,
                member: "Notify",
                signature: "susssasa{sv}i"
            );

            writer.WriteString("Shiny");                              // app_name
            writer.WriteUInt32(0);                                    // replaces_id (0 = new)
            writer.WriteString("");                                   // app_icon
            writer.WriteString(notification.Title ?? string.Empty);   // summary
            writer.WriteString(BuildBody(notification));              // body

            // actions: alternating identifier/label pairs (as). "default" is the action the daemon invokes when the
            // notification itself is clicked - servers don't show it as a button
            var actions = new List<string> { DefaultActionKey, "Open" };
            foreach (var a in channel.Actions)
            {
                actions.Add(a.Identifier);
                actions.Add(a.Title);
            }
            writer.WriteArray(actions.ToArray());

            // hints: a{sv}
            var image = NotificationImages.Find(this.ImageDirectory, notification.Id.ToString());
            writer.WriteDictionary(BuildHints(notification, channel, presentation, image));

            writer.WriteInt32(GetExpireTimeout(notification)); // expire_timeout

            var msg = writer.CreateMessage();
            var nativeId = await conn.CallMethodAsync(
                msg,
                static (Message reply, object? _) =>
                {
                    var reader = reply.GetBodyReader();
                    return reader.ReadUInt32();
                }
            ).ConfigureAwait(false);

            var entry = new DisplayedNotification(notification, DateTimeOffset.UtcNow);
            this.displayed[nativeId] = entry;
            logger.LogDebug("Sent notification {ShinyId} as freedesktop id {NativeId}", notification.Id, nativeId);

            var expiry = GetExpiryDelay(notification);
            if (expiry != null)
                _ = this.ExpireAsync(nativeId, entry, expiry.Value);

            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to send notification {Id}", notification.Id);
            return false;
        }
    }


    /// <summary>
    /// The body: the message, then the subtitle after a blank line (freedesktop has no subtitle).
    /// </summary>
    internal static string BuildBody(Notification notification)
    {
        var message = notification.Message ?? String.Empty;
        if (notification.Subtitle.IsEmpty())
            return message;

        return message.Length == 0
            ? notification.Subtitle!
            : message + "\n\n" + notification.Subtitle;
    }


    /// <summary>
    /// expire_timeout in milliseconds - ExpiresAfter, or -1 (the daemon's default).
    /// </summary>
    internal static int GetExpireTimeout(Notification notification)
    {
        if (notification.ExpiresAfter == null)
            return -1;

        var ms = notification.ExpiresAfter.Value.TotalMilliseconds;
        return ms >= Int32.MaxValue ? Int32.MaxValue : Math.Max(1, (int)ms);
    }


    /// <summary>
    /// How long after it is shown Shiny closes a notification with <see cref="Notification.ExpiresAfter"/> itself.
    /// expire_timeout is only a hint - GNOME Shell ignores it and keeps the notification in its list - so Shiny does
    /// not rely on the daemon to expire it. Null when it has no expiry or one past what a timer can wait.
    /// </summary>
    internal static TimeSpan? GetExpiryDelay(Notification notification)
    {
        if (notification.ExpiresAfter is not { } after)
            return null;

        if (after <= TimeSpan.Zero)
            return TimeSpan.Zero;

        return after > MaxTimerDelay ? null : after;
    }


    // Task.Delay's limit (uint.MaxValue - 1 ms, ~49.7 days)
    static readonly TimeSpan MaxTimerDelay = TimeSpan.FromMilliseconds(UInt32.MaxValue - 1);


    async Task ExpireAsync(uint nativeId, DisplayedNotification entry, TimeSpan delay)
    {
        await Task.Delay(delay).ConfigureAwait(false);

        // only the notification this timer was started for - not one sent again since under the same freedesktop id
        var item = new KeyValuePair<uint, DisplayedNotification>(nativeId, entry);
        if (((ICollection<KeyValuePair<uint, DisplayedNotification>>)this.displayed).Remove(item))
        {
            logger.LogDebug("Notification {Id} expired", entry.Notification.Id);
            await this.CloseNativeAsync(nativeId).ConfigureAwait(false);
        }
    }


    internal static byte GetUrgency(Notification notification, Channel channel, NotificationPresentation presentation)
    {
        // silent: low urgency, so the daemon doesn't pop it over what the user is doing
        if (notification.Silent || !presentation.HasFlag(NotificationPresentation.Banner))
            return 0;

        return channel.Importance switch
        {
            ChannelImportance.Critical => (byte)2,
            ChannelImportance.High => (byte)2,
            ChannelImportance.Normal => (byte)1,
            _ => (byte)0
        };
    }


    /// <summary>
    /// The sound hint to send: (hint name, value), or null for the daemon's default sound. A notification's own Sound
    /// wins over the channel's custom sound - a file path goes as sound-file, anything else as a themed sound-name.
    /// </summary>
    internal static (string Hint, string Value)? GetSoundHint(Notification notification, Channel channel)
    {
        var sound = notification.Sound;
        if (sound.IsEmpty() && channel.Sound == ChannelSound.Custom && !channel.CustomSoundPath.IsEmpty())
            sound = channel.CustomSoundPath;

        if (sound.IsEmpty())
            return null;

        var isFile = sound!.StartsWith("file://", StringComparison.OrdinalIgnoreCase) || Path.IsPathRooted(sound);
        if (!isFile)
            return ("sound-name", sound);

        var path = sound.StartsWith("file://", StringComparison.OrdinalIgnoreCase) ? new Uri(sound).LocalPath : sound;
        return ("sound-file", path);
    }


    static Dictionary<string, VariantValue> BuildHints(Notification notification, Channel channel, NotificationPresentation presentation, string? imagePath)
    {
        var hints = new Dictionary<string, VariantValue>
        {
            ["urgency"] = VariantValue.Byte(GetUrgency(notification, channel, presentation))
        };

        var silent = !presentation.HasFlag(NotificationPresentation.Sound) || (channel.Sound == ChannelSound.None && notification.Sound.IsEmpty());
        if (silent)
        {
            hints["suppress-sound"] = VariantValue.Bool(true);
        }
        else
        {
            var sound = GetSoundHint(notification, channel);
            if (sound != null)
                hints[sound.Value.Hint] = VariantValue.String(sound.Value.Value);
        }

        if (imagePath != null)
            hints["image-path"] = VariantValue.String(imagePath);

        return hints;
    }


    async Task CloseNativeAsync(uint nativeId)
    {
        try
        {
            var conn = await this.EnsureConnectionAsync().ConfigureAwait(false);
            var writer = conn.GetMessageWriter();
            writer.WriteMethodCallHeader(
                destination: FreedesktopConstants.Service,
                path: FreedesktopConstants.ObjectPath,
                @interface: FreedesktopConstants.Interface,
                member: "CloseNotification",
                signature: "u"
            );
            writer.WriteUInt32(nativeId);
            var msg = writer.CreateMessage();
            await conn.CallMethodAsync(msg).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to close native notification {NativeId}", nativeId);
        }
    }


    const string DefaultActionKey = "default";


    /// <summary>
    /// One connection, shared by every call. A failed connect is not kept, and a connection the bus drops is forgotten,
    /// so the next call connects again instead of notifications staying broken until the process restarts.
    /// </summary>
    async Task<DBusConnection> EnsureConnectionAsync()
    {
        var current = this.connection;
        if (current != null)
            return current;

        await this.connectGate.WaitAsync().ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(this.disposed, this);
            if (this.connection != null)
                return this.connection;

            var address = DBusAddress.Session
                ?? throw new InvalidOperationException("No D-Bus session bus address is set - DBUS_SESSION_BUS_ADDRESS is empty");

            var created = new DBusConnection(address);
            try
            {
                await created.ConnectAsync().ConfigureAwait(false);
            }
            catch
            {
                created.Dispose();
                throw;
            }

            await this.TryWatchSignalsAsync(created).ConfigureAwait(false);
            this.connection = created;
            _ = this.ForgetWhenDisconnected(created);
            return created;
        }
        finally
        {
            this.connectGate.Release();
        }
    }


    async Task ForgetWhenDisconnected(DBusConnection conn)
    {
        try
        {
            var reason = await conn.DisconnectedAsync().ConfigureAwait(false);
            if (reason != null && !this.disposed)
                logger.LogWarning(reason, "freedesktop notifications connection was lost - reconnecting on the next call");
        }
        catch
        {
            // the reason does not matter here - only that it is gone
        }
        Interlocked.CompareExchange(ref this.connection, null, conn);
    }


    /// <summary>
    /// Subscribes to the daemon's ActionInvoked (a click or action button) and NotificationClosed signals. Notifications
    /// still send without them, so a failure here is logged rather than thrown.
    /// </summary>
    async Task TryWatchSignalsAsync(DBusConnection conn)
    {
        try
        {
            await conn.AddMatchAsync(
                new MatchRule
                {
                    Type = MessageType.Signal,
                    Path = FreedesktopConstants.ObjectPath,
                    Interface = FreedesktopConstants.Interface,
                    Member = "ActionInvoked"
                },
                static (Message msg, object? _) =>
                {
                    // ActionInvoked (us): read here, while the message is current, into plain values. Any app on the
                    // session bus can emit a signal under this name, so a malformed one reads as id 0 (never ours)
                    // rather than throwing inside Tmds
                    try
                    {
                        var reader = msg.GetBodyReader();
                        var id = reader.ReadUInt32();
                        var actionKey = reader.ReadString();
                        return (Id: id, ActionKey: actionKey);
                    }
                    catch
                    {
                        return (Id: 0u, ActionKey: string.Empty);
                    }
                },
                static (Tmds.DBus.Protocol.Notification<(uint Id, string ActionKey)> n) =>
                {
                    // IsCompletion first: on a value notification reading Exception throws, and a handler that
                    // throws disconnects the whole connection (CLAUDE.md, D-Bus rule 3)
                    if (n.IsCompletion)
                        return;

                    var manager = (NotificationManager)n.State!;
                    try
                    {
                        manager.OnActionInvoked(n.Value.Id, n.Value.ActionKey);
                    }
                    catch (Exception ex)
                    {
                        manager.LogSignalError(ex, "ActionInvoked");
                    }
                },
                emitOnCapturedContext: false,
                ObserverFlags.None,
                this
            ).ConfigureAwait(false);

            await conn.AddMatchAsync(
                new MatchRule
                {
                    Type = MessageType.Signal,
                    Path = FreedesktopConstants.ObjectPath,
                    Interface = FreedesktopConstants.Interface,
                    Member = "NotificationClosed"
                },
                static (Message msg, object? _) =>
                {
                    // NotificationClosed (uu): the id, then the reason (1 expired, 2 dismissed by the user,
                    // 3 closed by CloseNotification, 4 undefined)
                    try
                    {
                        var reader = msg.GetBodyReader();
                        var id = reader.ReadUInt32();
                        var reason = reader.ReadUInt32();
                        return (Id: id, Reason: reason);
                    }
                    catch
                    {
                        return (Id: 0u, Reason: 0u);
                    }
                },
                static (Tmds.DBus.Protocol.Notification<(uint Id, uint Reason)> n) =>
                {
                    if (n.IsCompletion)
                        return;

                    var manager = (NotificationManager)n.State!;
                    try
                    {
                        manager.OnNotificationClosed(n.Value.Id, n.Value.Reason);
                    }
                    catch (Exception ex)
                    {
                        manager.LogSignalError(ex, "NotificationClosed");
                    }
                },
                emitOnCapturedContext: false,
                ObserverFlags.None,
                this
            ).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not watch freedesktop notification signals - taps and actions will not reach INotificationDelegate");
        }
    }


    void LogSignalError(Exception ex, string signal)
        => logger.LogError(ex, "Error processing {Signal}", signal);


    void OnActionInvoked(uint nativeId, string actionKey)
    {
        // the signal is broadcast for every app's notifications - only ours are in the map
        if (!this.displayed.TryGetValue(nativeId, out var displayed))
            return;

        displayed.Invoked = true;
        var action = actionKey == DefaultActionKey ? null : actionKey;
        var response = new NotificationResponse(displayed.Notification, action, null);
        _ = services.RunDelegates<INotificationDelegate>(x => x.OnEntry(response), logger);
    }


    void OnNotificationClosed(uint nativeId, uint reason)
    {
        // always forgotten, whatever closed it - and only ours are in the map
        if (!this.displayed.TryRemove(nativeId, out var displayed))
            return;

        var notification = displayed.Notification;
        this.DeleteImageIfUnused(notification.Id);

        if (reason == ClosedReasonDismissed && !displayed.Invoked)
            _ = services.RunDelegates<INotificationDelegate>(x => x.OnDismissed(notification), logger);
    }


    int schedulerRunning;

    async Task RunScheduledAsync()
    {
        // the timer doesn't wait for the previous tick - a hung notification daemon (Notify taking longer than a tick)
        // would otherwise send the same due one-shot again
        if (Interlocked.CompareExchange(ref this.schedulerRunning, 1, 0) != 0)
            return;

        try
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var n in this.pending.Values.ToList())
            {
                var channel = Channel.Default;
                if (!n.Channel.IsEmpty())
                {
                    var ch = channelManager.Get(n.Channel!);
                    if (ch != null) channel = ch;
                }

                if (n.ScheduleDate != null && n.ScheduleDate.Value <= now)
                {
                    this.pending.TryRemove(n.Id, out _);
                    await this.SendNativeAsync(n, channel).ConfigureAwait(false);
                    this.DeleteImageIfUnused(n.Id);
                }
                else if (
                    n.RepeatInterval != null &&
                    this.nextFire.TryGetValue(n.Id, out var due) &&
                    due <= n.RepeatInterval.TimeProvider.GetUtcNow()
                )
                {
                    // advance before sending so a slow D-Bus call can't fire the same occurrence twice. With nothing
                    // left before EndAt this is the last one - the notification leaves pending
                    var next = GetNextFire(n.RepeatInterval);
                    if (next == null)
                    {
                        this.pending.TryRemove(n.Id, out _);
                        this.nextFire.TryRemove(n.Id, out _);
                    }
                    else
                    {
                        this.nextFire[n.Id] = next.Value;
                    }
                    await this.SendNativeAsync(n, channel).ConfigureAwait(false);
                    if (next == null)
                        this.DeleteImageIfUnused(n.Id);
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Scheduled notifications run failed");
        }
        finally
        {
            Interlocked.Exchange(ref this.schedulerRunning, 0);
        }
    }


    /// <summary>
    /// The next time a repeating trigger is due, strictly after the trigger's current clock time (on or after StartAt
    /// when that is still ahead). Throws once the trigger has nothing left before its EndAt - use <see cref="GetNextFire"/>
    /// where that can happen.
    /// </summary>
    internal static DateTimeOffset CalculateNextFire(IntervalTrigger trigger)
        => GetNextFire(trigger) ?? throw new InvalidOperationException("The trigger has no occurrence left before its EndAt");


    /// <summary>
    /// The next time a repeating trigger is due, or null when it has finished (nothing left before its EndAt).
    /// </summary>
    internal static DateTimeOffset? GetNextFire(IntervalTrigger trigger)
        => trigger.GetNextOccurrence(trigger.TimeProvider.GetUtcNow());
}
