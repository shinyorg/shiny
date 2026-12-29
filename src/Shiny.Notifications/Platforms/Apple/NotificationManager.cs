using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoreGraphics;
using Foundation;
using UIKit;
using UserNotifications;
using CoreLocation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shiny.Extensions.Stores;
using Shiny.Extensions.Stores.Repositories;
using Shiny.Hosting;

namespace Shiny.Notifications;


public class NotificationManager(
    IosConfiguration configuration,
    IServiceProvider services,
    ILogger<NotificationManager> logger,
    IPlatform platform,
    IChannelManager channelManager,
    [FromKeyedServices(StoreKeys.Default)] IKeyValueStore settings
) : INotificationManager, ICanManageBadge, IIosLifecycle.INotificationHandler, IShinyStartupTask, IDisposable
{
    const string LastAccessStateKey = "Shiny.Notifications.LastAccessState";

    // iOS keeps at most 64 pending requests per app and drops the rest
    const int MaxPendingRequests = 64;

    // a response this soon after the app first became active (and before it ever went to the background) is the tap
    // that launched it - depending on the iOS version and scene setup it arrives just before or just after activation
    static readonly TimeSpan LaunchWindow = TimeSpan.FromSeconds(5);

    // UNNotificationPresentationOptions.Alert (banner + list) is obsolete, but a configuration may still carry it
    const UNNotificationPresentationOptions LegacyAlert = (UNNotificationPresentationOptions)(1 << 2);

    // UNNotificationDismissActionIdentifier - the binding keeps its constant internal
    const string DismissActionIdentifier = "com.apple.UNNotificationDismissActionIdentifier";

    readonly Lazy<IEnumerable<INotificationDelegate>> delegates = new(() => services.GetRequiredService<IEnumerable<INotificationDelegate>>());
    readonly Lazy<ISerializer> serializer = new(() => services.GetRequiredService<ISerializer>());
    readonly Lazy<IRepository> repository = new(() => services.GetRequiredService<IRepository>());
    readonly SemaphoreSlim gate = new(1, 1);
    readonly DisposableCollection observers = new();
    readonly object timerLock = new();
    Timer? expiryTimer;
    DateTimeOffset? firstActiveAt;
    bool wasBackgrounded;
    int accessRequestsInFlight;
    NotificationResponse? launchResponse;


    public NotificationResponse? LaunchResponse => this.launchResponse;

    public void AddChannel(Channel channel) => channelManager.Add(channel);
    public void RemoveChannel(string channelId) => channelManager.Remove(channelId);
    public void ClearChannels() => channelManager.Clear();
    public Channel? GetChannel(string channelId) => channelManager.Get(channelId);
    public IList<Channel> GetChannels() => channelManager.GetAll();

    int MaxOccurrences => Math.Max(1, configuration.MaxExpandedOccurrences);
    string ImageDirectory => Path.Combine(platform.Cache.FullName, "shiny-notification-images");

    // images of notifications whose occurrences are scheduled over time - kept until the last one is scheduled
    string RepeatImageDirectory => Path.Combine(platform.AppData.FullName, "shiny-notification-images");


    public void Start()
    {
        this.observers.Add(UIApplication.Notifications.ObserveDidBecomeActive((_, _) => this.OnBecameActive()));
        this.observers.Add(UIApplication.Notifications.ObserveDidEnterBackground((_, _) => this.wasBackgrounded = true));

        // a background launch (location, BLE, fetch) posts no DidEnterBackground - a later tap is not the launch.
        // A launch from a tap is Inactive here
        platform.InvokeOnMainThread(() =>
        {
            if (UIApplication.SharedApplication.ApplicationState == UIApplicationState.Background)
                this.wasBackgrounded = true;
        });

        // tops up occurrences and expires notifications for a launch that never becomes active (background launch)
        _ = this.RunMaintenance();
    }


    public void Dispose()
    {
        this.observers.Dispose();
        lock (this.timerLock)
        {
            this.expiryTimer?.Dispose();
            this.expiryTimer = null;
        }
    }


    public Task<int> GetBadge() => platform.InvokeOnMainThreadAsync<int>(() =>
        (int)UIApplication.SharedApplication.ApplicationIconBadgeNumber
    );


    public Task SetBadge(int? badge) => platform.InvokeOnMainThreadAsync(() =>
        UIApplication.SharedApplication.ApplicationIconBadgeNumber = badge ?? 0
    );


    Task ICanManageBadge.SetBadge(int value) => this.SetBadge(value);


    public async Task<AccessState> GetCurrentAccess(AccessRequestFlags flags = AccessRequestFlags.Notification)
    {
        var current = await UNUserNotificationCenter.Current.GetNotificationSettingsAsync();
        return ToAccessState(current.AuthorizationStatus);
    }


    public async Task<NotificationAccessStatus> GetAccessStatus()
    {
        var current = await UNUserNotificationCenter.Current.GetNotificationSettingsAsync().ConfigureAwait(false);

        return new NotificationAccessStatus(
            ToAccessState(current.AuthorizationStatus),
            Alert: ToBool(current.AlertSetting),
            Sound: ToBool(current.SoundSetting),
            Badge: ToBool(current.BadgeSetting),
            Provisional: current.AuthorizationStatus == UNAuthorizationStatus.Provisional,
            CriticalAlert: ToBool(current.CriticalAlertSetting),
            TimeSensitive: ToBool(current.TimeSensitiveSetting),
#if IOS && !MACCATALYST
            CarPlay: ToBool(current.CarPlaySetting)
#else
            CarPlay: null
#endif
        );
    }


    public Task<AccessState> RequestAccess(AccessRequestFlags access)
    {
        var tcs = new TaskCompletionSource<AccessState>();

        // the prompt resigns and re-activates the app - no access change is reported until the answer is stored
        Interlocked.Increment(ref this.accessRequestsInFlight);
        try
        {
            UNUserNotificationCenter.Current.RequestAuthorization(
                configuration.UNAuthorizationOptions,
                (approved, error) =>
                {
                    try
                    {
                        if (error != null)
                        {
                            tcs.TrySetException(new Exception(error.Description));
                        }
                        else
                        {
                            var state = approved ? AccessState.Available : AccessState.Denied;

                            // the app asked for it - only a change made outside the app is reported to OnAccessChanged
                            settings.Set(LastAccessStateKey, (int)state);
                            tcs.TrySetResult(state);
                        }
                    }
                    finally
                    {
                        Interlocked.Decrement(ref this.accessRequestsInFlight);
                    }
                });
        }
        catch
        {
            Interlocked.Decrement(ref this.accessRequestsInFlight);
            throw;
        }

        return tcs.Task;
    }


    public Task<bool> OpenSettings(string? channelId = null) => platform.InvokeTaskOnMainThread(async () =>
    {
        try
        {
            var url = OperatingSystem.IsIOSVersionAtLeast(15, 4) || OperatingSystem.IsMacCatalyst()
                ? UIApplication.OpenNotificationSettingsUrl
                : UIApplication.OpenSettingsUrlString;

            var nsurl = new NSUrl(url.ToString());
            return await UIApplication
                .SharedApplication
                .OpenUrlAsync(nsurl, new UIApplicationOpenUrlOptions())
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not open the notification settings");
            return false;
        }
    });


    public async Task<Notification?> GetNotification(int notificationId)
        => (await this.GetPendingNotifications()).FirstOrDefault(x => x.Id == notificationId);


    public async Task<IList<Notification>> GetPendingNotifications()
    {
        var requests = await UNUserNotificationCenter
            .Current
            .GetPendingNotificationRequestsAsync()
            .ConfigureAwait(false);

        var list = requests
            .Where(x => !IsOccurrence(x.Identifier))
            .Select(x => (Notification)x.FromNative(this.serializer.Value))
            .ToList();

        // occurrences scheduled one by one show as the one notification they belong to
        var repeating = requests
            .Where(x => IsOccurrence(x.Identifier))
            .OrderBy(x => x.Identifier, StringComparer.Ordinal)
            .Select(x => (Notification)x.FromNative(this.serializer.Value))
            .GroupBy(x => x.Id)
            .Select(x => x.First())
            .ToList();
        list.AddRange(repeating);

        // a repeat with occurrences left that aren't scheduled yet (the app hasn't been active to top them up)
        var now = DateTimeOffset.UtcNow;
        var ids = list.Select(x => x.Id).ToHashSet();
        var waiting = this.repository
            .Value
            .GetAll<AppleNotification>()
            .Where(x => !ids.Contains(x.Id))
            .Where(x => x.RepeatInterval?.GetNextOccurrence(now) != null)
            .ToList();
        list.AddRange(waiting);

        return list;
    }


    public async Task<IList<DeliveredNotification>> GetDeliveredNotifications()
    {
        var delivered = await UNUserNotificationCenter
            .Current
            .GetDeliveredNotificationsAsync()
            .ConfigureAwait(false);

        return delivered
            .Select(x => new DeliveredNotification(
                x.Request.FromNative(this.serializer.Value),
                new DateTimeOffset(x.Date.ToDateTime())
            ))
            .ToList();
    }


    public Task Send(Notification notification) => platform.InvokeTaskOnMainThread(async () =>
    {
        notification.AssertValid();

#if MACCATALYST
        // no location trigger is built on Mac Catalyst - without this the notification showed at once
        if (notification.Geofence != null)
            throw new NotSupportedException("Geofence notifications are not supported on Mac Catalyst");
#endif

        if (notification.Id == 0)
            notification.Id = settings.IncrementValue("NotificationId");

        var channel = Channel.Default;
        if (!notification.Channel.IsEmpty())
        {
            channel = channelManager.Get(notification.Channel!);
            if (channel == null)
                throw new InvalidOperationException($"{notification.Channel} does not exist");
        }
        var apple = notification.TryToNative<AppleNotification>();

        await this.gate.WaitAsync().ConfigureAwait(false);
        try
        {
            // a notification sent again under its id replaces every occurrence it had scheduled
            await this.RemovePending(apple.Id, true).ConfigureAwait(false);
            await this.RemoveDelivered(apple.Id, true).ConfigureAwait(false);
            this.ForgetRepeat(apple.Identifier);

            var now = DateTimeOffset.UtcNow;
            if (apple.RepeatInterval != null && IsScheduledByOccurrence(apple.RepeatInterval, now))
            {
                await this.SendByOccurrence(apple, channel, now).ConfigureAwait(false);
            }
            else
            {
                var content = this.GetContent(apple, channel);
                var image = await this.TryCreateImageAttachment(apple).ConfigureAwait(false);
                if (image != null)
                    content.Attachments = [.. content.Attachments ?? [], image];

                var finalContent = await this.ApplyCommunication(apple, content).ConfigureAwait(false);
                var request = UNNotificationRequest.FromIdentifier(
                    apple.Identifier,
                    finalContent,
                    this.GetTrigger(apple)
                );

                await UNUserNotificationCenter
                    .Current
                    .AddNotificationRequestAsync(request)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            this.gate.Release();
        }
    });


    public async Task Cancel(CancelScope scope)
    {
        await this.gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (scope == CancelScope.All || scope == CancelScope.Pending)
            {
                UNUserNotificationCenter.Current.RemoveAllPendingNotificationRequests();
                this.repository.Value.Clear<AppleNotification>();
                NotificationImages.DeleteExcept(this.RepeatImageDirectory, []);
            }

            if (scope == CancelScope.All || scope == CancelScope.DisplayedOnly)
                UNUserNotificationCenter.Current.RemoveAllDeliveredNotifications();
        }
        finally
        {
            this.gate.Release();
        }
    }


    public Task Cancel(int notificationId) => this.Cancel(notificationId, CancelScope.All);


    public async Task Cancel(int id, CancelScope scope)
    {
        await this.gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (scope != CancelScope.DisplayedOnly)
            {
                await this.RemovePending(id, false).ConfigureAwait(false);
                this.ForgetRepeat(id.ToString());
            }

            if (scope != CancelScope.Pending)
                await this.RemoveDelivered(id, false).ConfigureAwait(false);
        }
        finally
        {
            this.gate.Release();
        }
    }


    /// <summary>
    /// Copies or downloads <see cref="Notification.ImageUri"/> (or writes <see cref="Notification.ImageData"/>) into the
    /// cache and wraps it as an attachment, which iOS moves into its own store when the request is added. Null (logged)
    /// when there is no image or it can't be read.
    /// </summary>
    protected virtual async Task<UNNotificationAttachment?> TryCreateImageAttachment(Notification notification)
    {
        if (!notification.HasImage())
            return null;

        var path = await NotificationImages
            .TryStore(notification, this.ImageDirectory, $"{notification.Id}-{Guid.NewGuid():N}", logger, LoadImageResource)
            .ConfigureAwait(false);

        return path == null ? null : this.CreateImageAttachment(notification, path);
    }


    /// <summary>
    /// An app image for "resource://&lt;name&gt;" - from the bundle or the asset catalog, as PNG
    /// </summary>
    protected static byte[]? LoadImageResource(string name)
    {
        // named images are shared (cached by the OS and by the managed wrapper) - not disposed here
        var image = UIImage.FromBundle(name);
        using var png = image?.AsPNG();
        return png?.ToArray();
    }


    protected UNNotificationAttachment? CreateImageAttachment(Notification notification, string path)
    {
        var options = new UNNotificationAttachmentOptions();
        if (notification is AppleNotification apple)
        {
            if (apple.HideThumbnail != null)
                options.ThumbnailHidden = apple.HideThumbnail;

            if (apple.ThumbnailClippingRect is { } clip)
                options.ThumbnailClippingRect = new CGRect(clip.X, clip.Y, clip.Width, clip.Height);
        }

        var attachment = UNNotificationAttachment.FromIdentifier("shiny-image", NSUrl.FromFilename(path), options, out var error);
        if (error != null)
        {
            logger.LogWarning("Notification image '{ImageUri}' is not a supported attachment ({Error}) - sending without it", notification.ImageUri, error.LocalizedDescription);
            File.Delete(path);
            return null;
        }
        return attachment;
    }


    protected virtual UNMutableNotificationContent GetContent(Notification notification, Channel channel)
    {
        var content = new UNMutableNotificationContent
        {
            Title = notification.Title!,
            Body = notification.Message!
        };

        if (!notification.Subtitle.IsEmpty())
            content.Subtitle = notification.Subtitle!;

        if (!notification.Thread.IsEmpty())
            content.ThreadIdentifier = notification.Thread!;

        var presentation = notification.GetProposedPresentation(NotificationPresentation.Default);
        if (notification.BadgeCount != null && presentation.HasFlag(NotificationPresentation.Badge))
            content.Badge = notification.BadgeCount.Value;

        content.UserInfo = this.GetUserInfo(notification);

        if (notification is AppleNotification apple)
        {
            content.TargetContentIdentifier = apple.TargetContentIdentifier;

            if ((OperatingSystem.IsIOSVersionAtLeast(16) || OperatingSystem.IsMacCatalystVersionAtLeast(16)))
            {
                content.FilterCriteria = apple.FilterCriteria;
                content.RelevanceScore = apple.RelevanceScore;
            }

            if (apple.Attachments != null)
                content.Attachments = apple.Attachments;
        }
        this.ApplyChannel(notification, channel, content);
        return content;
    }


    protected virtual void ApplyChannel(Notification notification, Channel channel, UNMutableNotificationContent native)
    {
        var apple = notification as AppleNotification;
        var presentation = notification.GetProposedPresentation(NotificationPresentation.Default);

        // without a banner it goes quietly to the notification list
        var level = apple?.InterruptionLevel ?? (presentation.HasFlag(NotificationPresentation.Banner)
            ? channel.Importance switch
            {
                ChannelImportance.Low => UNNotificationInterruptionLevel.Passive2,
                ChannelImportance.High => UNNotificationInterruptionLevel.TimeSensitive2,
                ChannelImportance.Critical => UNNotificationInterruptionLevel.Critical2,
                _ => UNNotificationInterruptionLevel.Active2
            }
            : UNNotificationInterruptionLevel.Passive2);

        native.InterruptionLevel = level;
        native.CategoryIdentifier = channel.Identifier;

        if (!presentation.HasFlag(NotificationPresentation.Sound))
            return;

        var critical =
            configuration.UNAuthorizationOptions.HasFlag(UNAuthorizationOptions.CriticalAlert) &&
            level == UNNotificationInterruptionLevel.Critical2;

        var volume = apple?.CriticalSoundVolume is float v ? Math.Clamp(v, 0f, 1f) : (float?)null;
        var sound = notification.Sound.IsEmpty()
            ? channel.Sound switch
            {
                ChannelSound.High or ChannelSound.Default => GetDefaultSound(critical, volume),
                ChannelSound.Custom => GetNamedSound(channel.CustomSoundPath!, critical, volume),
                _ => null
            }
            : GetNamedSound(notification.Sound!, critical, volume);

        if (sound != null)
            native.Sound = sound;
    }


    static UNNotificationSound GetDefaultSound(bool critical, float? volume)
    {
        if (!critical)
            return UNNotificationSound.Default;

        return volume == null
            ? UNNotificationSound.DefaultCriticalSound
            : UNNotificationSound.GetDefaultCriticalSound(volume.Value);
    }


    static UNNotificationSound GetNamedSound(string name, bool critical, float? volume)
    {
        if (!critical)
            return UNNotificationSound.GetSound(name);

        return volume == null
            ? UNNotificationSound.GetCriticalSound(name)
            : UNNotificationSound.GetCriticalSound(name, volume.Value);
    }


    protected virtual UNNotificationTrigger? GetTrigger(Notification notification)
    {
        UNNotificationTrigger? trigger = null;

        if (notification.Geofence != null)
        {
#if IOS && !MACCATALYST
            // UNLocationNotificationTrigger only takes a CLRegion: CLCircularRegion is deprecated for region monitoring
            // (iOS 17 CLMonitor), not for location triggers, which have no replacement
#pragma warning disable CA1416, CA1422
            var geo = notification.Geofence!;
            var region = new CLCircularRegion(
                new CLLocationCoordinate2D(geo.Center!.Latitude, geo.Center!.Longitude),
                geo.Radius!.TotalMeters,
                notification.Id.ToString()
            )
            {
                NotifyOnEntry = geo.NotifyOnEntry,
                NotifyOnExit = geo.NotifyOnExit
            };
            trigger = UNLocationNotificationTrigger.CreateTrigger(region, geo.Repeat);
#pragma warning restore CA1416, CA1422
#endif
        }
        else if (notification.ScheduleDate != null)
        {
            trigger = CreateDateTrigger(notification.ScheduleDate.Value);
        }
        else if (notification.RepeatInterval != null)
        {
            var tcfg = notification.RepeatInterval!;
            if (tcfg.Interval != null)
            {
                // UserNotifications raises a native exception for a repeating interval under a minute
                if (tcfg.Interval.Value < TimeSpan.FromMinutes(1))
                    throw new InvalidOperationException("A repeating Interval must be at least 1 minute on Apple platforms");

                trigger = UNTimeIntervalNotificationTrigger.CreateTrigger(
                    tcfg.Interval.Value.TotalSeconds,
                    true
                );
            }
            else
            {
                var component = new NSDateComponents
                {
                    Hour = tcfg.TimeOfDay!.Value.Hours,
                    Minute = tcfg.TimeOfDay!.Value.Minutes,
                    Second = tcfg.TimeOfDay!.Value.Seconds
                };
                if (tcfg.DayOfWeek != null)
                    component.Weekday = (int)tcfg.DayOfWeek + 1;

                if (tcfg.DayOfMonth != null)
                    component.Day = tcfg.DayOfMonth.Value;

                if (tcfg.Month != null)
                    component.Month = tcfg.Month.Value;

                trigger = UNCalendarNotificationTrigger.CreateTrigger(component, true);
            }
        }

        return trigger;
    }


    /// <summary>
    /// A one-shot trigger at an absolute instant
    /// </summary>
    protected static UNCalendarNotificationTrigger CreateDateTrigger(DateTimeOffset at)
    {
        // UTC components with their time zone (and calendar) set fire at that absolute instant. Bare local
        // components are "floating" and fire at that wall-clock time in whatever zone the device is in by then
        var dt = at.UtcDateTime;
        return UNCalendarNotificationTrigger.CreateTrigger(
            new NSDateComponents
            {
                Calendar = new NSCalendar(NSCalendarType.Gregorian),
                TimeZone = NSTimeZone.FromGMT(0),
                Year = dt.Year,
                Month = dt.Month,
                Day = dt.Day,
                Hour = dt.Hour,
                Minute = dt.Minute,
                Second = dt.Second
            },
            false
        );
    }


    public async void OnDidReceiveNotificationResponse(UNNotificationResponse response, Action completionHandler)
    {
        var t = response.Notification?.Request?.Trigger;
        if (t is UNPushNotificationTrigger)
            return;

        // async void - nothing may escape, and the completion handler must always run
        try
        {
            var shiny = response.FromNative(this.serializer.Value);

            if (response.ActionIdentifier == DismissActionIdentifier)
            {
                await this.delegates
                    .Value
                    .RunDelegates(x => x.OnDismissed(shiny.Notification), logger)
                    .ConfigureAwait(false);
            }
            else
            {
                if (this.launchResponse == null && this.IsLaunching())
                    this.launchResponse = shiny;

                await this.delegates
                    .Value
                    .RunDelegates(x => x.OnEntry(shiny), logger)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to process the notification response");
        }
        finally
        {
            platform.InvokeOnMainThread(() =>
                completionHandler.Invoke()
            );
        }
        await this.RunMaintenance().ConfigureAwait(false);
    }


    public async void OnWillPresentNotification(UNNotification notification, Action<UNNotificationPresentationOptions> completionHandler)
    {
        var t = notification?.Request?.Trigger;
        if (t is UNPushNotificationTrigger)
            return;

        var completed = 0;
        void Complete(UNNotificationPresentationOptions options)
        {
            if (Interlocked.Exchange(ref completed, 1) == 0)
                platform.InvokeOnMainThread(() => completionHandler.Invoke(options));
        }

        Notification? shiny = null;
        var options = configuration.PresentationOptions;
        try
        {
            if (notification?.Request != null)
            {
                shiny = notification.Request.FromNative(this.serializer.Value);
                if (shiny.Geofence?.IsExpired(DateTimeOffset.UtcNow) == true)
                {
                    // its trigger outlived ExpiresAt - never shown, and the trigger goes
                    options = UNNotificationPresentationOptions.None;
                    UNUserNotificationCenter.Current.RemovePendingNotificationRequests([notification.Request.Identifier]);
                    shiny = null;
                }
                else
                {
                    var proposed = shiny.GetProposedPresentation(ToPresentation(configuration.PresentationOptions));
                    var resolved = await this.delegates
                        .Value
                        .ResolvePresentation(shiny, proposed, logger)
                        .ConfigureAwait(false);

                    options = ToPresentationOptions(resolved);
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to resolve the notification presentation");
        }
        finally
        {
            Complete(options);
        }

        if (shiny != null)
        {
            var received = shiny;
            await this.delegates
                .Value
                .RunDelegates(x => x.OnReceived(received), logger)
                .ConfigureAwait(false);
        }
        await this.RunMaintenance().ConfigureAwait(false);
    }


    bool IsLaunching()
    {
        if (this.wasBackgrounded)
            return false;

        return this.firstActiveAt == null || DateTimeOffset.UtcNow - this.firstActiveAt.Value < LaunchWindow;
    }


    async void OnBecameActive()
    {
        this.firstActiveAt ??= DateTimeOffset.UtcNow;
        try
        {
            await this.CheckAccessChanged().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not check for a notification access change");
        }
        await this.RunMaintenance().ConfigureAwait(false);
    }


    async Task CheckAccessChanged()
    {
        // the app's own prompt is answering - its callback stores the new state
        if (Volatile.Read(ref this.accessRequestsInFlight) > 0)
            return;

        var current = await this.GetCurrentAccess().ConfigureAwait(false);
        if (Volatile.Read(ref this.accessRequestsInFlight) > 0)
            return;

        var known = settings.Contains(LastAccessStateKey);
        var previous = settings.Get(LastAccessStateKey, -1);
        settings.Set(LastAccessStateKey, (int)current);

        if (known && previous != (int)current)
        {
            await this.delegates
                .Value
                .RunDelegates(x => x.OnAccessChanged(current), logger)
                .ConfigureAwait(false);
        }
    }


    /// <summary>
    /// Schedules more occurrences of repeats sent one by one, removes delivered notifications past their
    /// <see cref="Notification.ExpiresAfter"/> and location triggers past <see cref="GeofenceTrigger.ExpiresAt"/>.
    /// </summary>
    async Task RunMaintenance()
    {
        try
        {
            await this.gate.WaitAsync().ConfigureAwait(false);
            try
            {
                await this.TopUpOccurrences().ConfigureAwait(false);
                await this.RemoveExpired().ConfigureAwait(false);
            }
            finally
            {
                this.gate.Release();
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Notification maintenance failed");
        }
    }


    async Task RemoveExpired()
    {
        var center = UNUserNotificationCenter.Current;
        var now = DateTimeOffset.UtcNow;
        var delivered = await center.GetDeliveredNotificationsAsync().ConfigureAwait(false);

        var expiries = delivered
            .Select(x => (x.Request.Identifier, ExpiresAt: this.GetExpiry(x)))
            .Where(x => x.ExpiresAt != null)
            .ToList();

        var expired = expiries
            .Where(x => x.ExpiresAt <= now)
            .Select(x => x.Identifier)
            .ToArray();

        if (expired.Length > 0)
        {
            logger.LogDebug("Removing {Count} expired notification(s)", expired.Length);
            center.RemoveDeliveredNotifications(expired);
        }

        var next = expiries
            .Where(x => x.ExpiresAt > now)
            .Select(x => x.ExpiresAt)
            .Min();
        this.ScheduleExpiryCheck(next, now);

#if IOS && !MACCATALYST
        var pending = await center.GetPendingNotificationRequestsAsync().ConfigureAwait(false);
        var expiredTriggers = pending
            .Where(x => x.Trigger is UNLocationNotificationTrigger)
            .Where(x => ApplePlatformExtensions.TryGetStored(x, this.serializer.Value)?.Geofence?.IsExpired(now) == true)
            .Select(x => x.Identifier)
            .ToArray();

        if (expiredTriggers.Length > 0)
        {
            logger.LogDebug("Removing {Count} expired geofence notification(s)", expiredTriggers.Length);
            center.RemovePendingNotificationRequests(expiredTriggers);
        }
#endif
    }


    DateTimeOffset? GetExpiry(UNNotification delivered)
    {
        var stored = ApplePlatformExtensions.TryGetStored(delivered.Request, this.serializer.Value);
        if (stored?.ExpiresAfter == null)
            return null;

        return new DateTimeOffset(delivered.Date.ToDateTime()).Add(stored.ExpiresAfter.Value);
    }


    // while the app runs, an expiring notification is removed on time
    void ScheduleExpiryCheck(DateTimeOffset? at, DateTimeOffset now)
    {
        lock (this.timerLock)
        {
            this.expiryTimer?.Dispose();
            this.expiryTimer = null;
            if (at == null)
                return;

            var due = at.Value - now + TimeSpan.FromSeconds(1);
            if (due > TimeSpan.FromDays(1))
                due = TimeSpan.FromDays(1);

            this.expiryTimer = new Timer(_ => _ = this.RunMaintenance(), null, due, Timeout.InfiniteTimeSpan);
        }
    }


    async Task SendByOccurrence(AppleNotification notification, Channel channel, DateTimeOffset now)
    {
        var occurrences = notification.RepeatInterval!.GetExpandedOccurrences(this.MaxOccurrences);
        if (occurrences.Count == 0)
        {
            logger.LogWarning("Notification {NotificationId} has no occurrence left before its EndAt - nothing was scheduled", notification.Id);
            return;
        }

        // kept (with its image) so later occurrences can be scheduled when the app is next active
        this.repository.Value.Set(notification);
        await NotificationImages
            .TryStore(notification, this.RepeatImageDirectory, notification.Identifier, logger, LoadImageResource)
            .ConfigureAwait(false);

        var pending = await UNUserNotificationCenter.Current.GetPendingNotificationRequestsAsync().ConfigureAwait(false);
        await this.ScheduleOccurrences(notification, channel, occurrences, pending).ConfigureAwait(false);
    }


    async Task TopUpOccurrences()
    {
        var repeats = this.repository.Value.GetAll<AppleNotification>();
        if (repeats.Count == 0)
            return;

        var pending = await UNUserNotificationCenter.Current.GetPendingNotificationRequestsAsync().ConfigureAwait(false);
        foreach (var notification in repeats)
        {
            try
            {
                await this.TopUp(notification, pending).ConfigureAwait(false);

                // the next one counts what this one added toward the 64 request limit
                pending = await UNUserNotificationCenter.Current.GetPendingNotificationRequestsAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not schedule more occurrences of notification {NotificationId}", notification.Id);
            }
        }
    }


    async Task TopUp(AppleNotification notification, UNNotificationRequest[] pending)
    {
        var trigger = notification.RepeatInterval;
        if (trigger == null)
        {
            this.ForgetRepeat(notification.Identifier);
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var channel = channelManager.Get(notification.Channel ?? Channel.Default.Identifier) ?? Channel.Default;
        var mine = pending
            .Where(x => IsOccurrence(x.Identifier) && ApplePlatformExtensions.IsFor(x.Identifier, notification.Id))
            .ToList();

        if (!IsScheduledByOccurrence(trigger, now))
        {
            // a calendar repeat past its StartAt - from here the OS repeats it
            await this.SendNatively(notification, channel, mine).ConfigureAwait(false);
            return;
        }

        var last = mine.Select(x => ApplePlatformExtensions.GetOccurrenceTime(x.Identifier)).Max();
        var after = last != null && last > now ? last.Value : now;
        var needed = this.MaxOccurrences - mine.Count;
        IReadOnlyList<DateTimeOffset> occurrences = needed > 0
            ? trigger.GetOccurrences(after, needed)
            : [];

        if (mine.Count == 0 && occurrences.Count == 0)
        {
            logger.LogDebug("Notification {NotificationId} has no occurrence left - it is finished", notification.Id);
            this.ForgetRepeat(notification.Identifier);
            return;
        }

        if (occurrences.Count > 0)
            await this.ScheduleOccurrences(notification, channel, occurrences, pending).ConfigureAwait(false);
    }


    async Task SendNatively(AppleNotification notification, Channel channel, List<UNNotificationRequest> occurrences)
    {
        UNUserNotificationCenter.Current.RemovePendingNotificationRequests(occurrences.Select(x => x.Identifier).ToArray());

        var content = this.GetContent(notification, channel);
        var image = this.CopyRepeatImage(notification);
        if (image != null)
            content.Attachments = [.. content.Attachments ?? [], image];

        var finalContent = await this.ApplyCommunication(notification, content).ConfigureAwait(false);
        var request = UNNotificationRequest.FromIdentifier(notification.Identifier, finalContent, this.GetTrigger(notification));
        await UNUserNotificationCenter.Current.AddNotificationRequestAsync(request).ConfigureAwait(false);

        this.ForgetRepeat(notification.Identifier);
    }


    async Task ScheduleOccurrences(AppleNotification notification, Channel channel, IReadOnlyList<DateTimeOffset> occurrences, UNNotificationRequest[] pending)
    {
        var mine = pending.Count(x => ApplePlatformExtensions.IsFor(x.Identifier, notification.Id));
        var room = MaxPendingRequests - pending.Length;
        var count = Math.Min(occurrences.Count, Math.Max(room, mine == 0 ? 1 : 0));
        if (count < occurrences.Count)
        {
            logger.LogWarning(
                "Notification {NotificationId}: only {Count} of {Wanted} occurrences were scheduled - iOS keeps at most {Max} pending notifications per app. More are scheduled when the app is next active",
                notification.Id,
                count,
                occurrences.Count,
                MaxPendingRequests
            );
        }
        if (count == 0)
            return;

        // the communication update (and its donation) once - each occurrence gets a copy with its own image file.
        // iOS moves an attachment's file when a request is added, so the app's own Attachments go on the first only
        var baseContent = await this.ApplyCommunication(notification, this.GetContent(notification, channel)).ConfigureAwait(false);
        var userAttachments = notification.Attachments ?? [];
        var first = true;
        foreach (var at in occurrences.Take(count))
        {
            var content = (UNMutableNotificationContent)baseContent.MutableCopy();
            var attachments = first ? userAttachments.ToList() : new List<UNNotificationAttachment>();
            first = false;

            var image = this.CopyRepeatImage(notification);
            if (image != null)
                attachments.Add(image);

            content.Attachments = attachments.ToArray();

            var request = UNNotificationRequest.FromIdentifier(
                ApplePlatformExtensions.GetOccurrenceIdentifier(notification.Id, at),
                content,
                CreateDateTrigger(at)
            );
            await UNUserNotificationCenter.Current.AddNotificationRequestAsync(request).ConfigureAwait(false);
        }
    }


    // iOS moves an attachment's file into its own store, so every request gets its own copy of the kept image
    UNNotificationAttachment? CopyRepeatImage(AppleNotification notification)
    {
        try
        {
            var source = NotificationImages.Find(this.RepeatImageDirectory, notification.Identifier);
            if (source == null)
                return null;

            Directory.CreateDirectory(this.ImageDirectory);
            var path = Path.Combine(this.ImageDirectory, $"{notification.Id}-{Guid.NewGuid():N}{Path.GetExtension(source)}");
            File.Copy(source, path, true);
            return this.CreateImageAttachment(notification, path);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The image of notification {NotificationId} could not be attached", notification.Id);
            return null;
        }
    }


    void ForgetRepeat(string identifier)
    {
        this.repository.Value.Remove<AppleNotification>(identifier);
        NotificationImages.Delete(this.RepeatImageDirectory, identifier);
    }


    Task<UNNotificationContent> ApplyCommunication(Notification notification, UNMutableNotificationContent content)
        // a Sender makes it a communication notification (INSendMessageIntent) - the content iOS hands back replaces ours
        => AppleCommunicationNotifications.TryApply(notification, content, this.ImageDirectory, logger);


    async Task RemovePending(int id, bool occurrencesOnly)
    {
        var pending = await UNUserNotificationCenter.Current.GetPendingNotificationRequestsAsync().ConfigureAwait(false);
        var ids = pending
            .Select(x => x.Identifier)
            .Where(x => ApplePlatformExtensions.IsFor(x, id))
            .Where(x => !occurrencesOnly || IsOccurrence(x))
            .Append(id.ToString())
            .Distinct()
            .ToArray();

        UNUserNotificationCenter.Current.RemovePendingNotificationRequests(ids);
    }


    async Task RemoveDelivered(int id, bool occurrencesOnly)
    {
        var delivered = await UNUserNotificationCenter.Current.GetDeliveredNotificationsAsync().ConfigureAwait(false);
        var ids = delivered
            .Select(x => x.Request.Identifier)
            .Where(x => ApplePlatformExtensions.IsFor(x, id))
            .Where(x => !occurrencesOnly || IsOccurrence(x));

        // a notification sent again replaces its own delivered one when it is delivered - only stray occurrences go
        if (!occurrencesOnly)
            ids = ids.Append(id.ToString());

        var array = ids.Distinct().ToArray();
        if (array.Length > 0)
            UNUserNotificationCenter.Current.RemoveDeliveredNotifications(array);
    }


    NSDictionary GetUserInfo(Notification notification)
    {
        var info = new NSMutableDictionary();
        foreach (var pair in notification.Payload ?? new Dictionary<string, string>(0))
            info[new NSString(pair.Key)] = new NSString(pair.Value ?? String.Empty);

        try
        {
            // the whole notification, so delivered/pending/response notifications come back as they were sent
            var apple = notification.TryToNative<AppleNotification>();
            var json = this.serializer.Value.Serialize(apple);
            info[new NSString(ApplePlatformExtensions.NotificationKey)] = new NSString(json);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Notification {NotificationId} could not be stored with its request - it is rebuilt from the request instead", notification.Id);
        }
        return info;
    }


    /// <summary>
    /// A repeat the OS can't repeat itself - it has an EndAt, an anchored interval, or a StartAt still ahead - is
    /// scheduled one occurrence at a time
    /// </summary>
    static bool IsScheduledByOccurrence(IntervalTrigger trigger, DateTimeOffset now)
        => !trigger.IsOpenEnded || (trigger.StartAt != null && trigger.StartAt > now);


    static bool IsOccurrence(string identifier)
        => identifier.IndexOf(ApplePlatformExtensions.OccurrenceSeparator) >= 0;


    static AccessState ToAccessState(UNAuthorizationStatus status) => status switch
    {
        UNAuthorizationStatus.Authorized => AccessState.Available,
        UNAuthorizationStatus.Denied => AccessState.Denied,
        UNAuthorizationStatus.Provisional => AccessState.Available,
        UNAuthorizationStatus.Ephemeral => AccessState.Available,
        _ => AccessState.Unknown
    };


    static bool? ToBool(UNNotificationSetting setting) => setting switch
    {
        UNNotificationSetting.Enabled => true,
        UNNotificationSetting.Disabled => false,
        _ => null
    };


    static NotificationPresentation ToPresentation(UNNotificationPresentationOptions options)
    {
        var result = NotificationPresentation.Hidden;
        if (options.HasFlag(LegacyAlert))
            result |= NotificationPresentation.Banner | NotificationPresentation.List;

        if (options.HasFlag(UNNotificationPresentationOptions.Banner))
            result |= NotificationPresentation.Banner;

        if (options.HasFlag(UNNotificationPresentationOptions.List))
            result |= NotificationPresentation.List;

        if (options.HasFlag(UNNotificationPresentationOptions.Sound))
            result |= NotificationPresentation.Sound;

        if (options.HasFlag(UNNotificationPresentationOptions.Badge))
            result |= NotificationPresentation.Badge;

        return result;
    }


    static UNNotificationPresentationOptions ToPresentationOptions(NotificationPresentation presentation)
    {
        var result = UNNotificationPresentationOptions.None;
        if (presentation.HasFlag(NotificationPresentation.Banner))
            result |= UNNotificationPresentationOptions.Banner;

        if (presentation.HasFlag(NotificationPresentation.List))
            result |= UNNotificationPresentationOptions.List;

        if (presentation.HasFlag(NotificationPresentation.Sound))
            result |= UNNotificationPresentationOptions.Sound;

        if (presentation.HasFlag(NotificationPresentation.Badge))
            result |= UNNotificationPresentationOptions.Badge;

        return result;
    }
}
