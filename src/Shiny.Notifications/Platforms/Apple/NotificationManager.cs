using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Foundation;
using UIKit;
using UserNotifications;
using CoreLocation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shiny.Extensions.Stores;
using Shiny.Hosting;

namespace Shiny.Notifications;


public class NotificationManager(
    IosConfiguration configuration,
    IServiceProvider services,
    ILogger<NotificationManager> logger,
    IPlatform platform,
    IChannelManager channelManager,
    [FromKeyedServices(StoreKeys.Default)] IKeyValueStore settings
) : INotificationManager, ICanManageBadge, IIosLifecycle.INotificationHandler
{
    public void AddChannel(Channel channel) => channelManager.Add(channel);
    public void RemoveChannel(string channelId) => channelManager.Remove(channelId);
    public void ClearChannels() => channelManager.Clear();
    public Channel? GetChannel(string channelId) => channelManager.Get(channelId);
    public IList<Channel> GetChannels() => channelManager.GetAll();


    public Task<int> GetBadge() => platform.InvokeOnMainThreadAsync<int>(() =>
        (int)UIApplication.SharedApplication.ApplicationIconBadgeNumber
    );


    public Task SetBadge(int? badge) => platform.InvokeOnMainThreadAsync(() =>
        UIApplication.SharedApplication.ApplicationIconBadgeNumber = badge ?? 0
    );


    Task ICanManageBadge.SetBadge(int value) => this.SetBadge(value);


    public async Task<AccessState> GetCurrentAccess(AccessRequestFlags flags = AccessRequestFlags.Notification)
    {
        var settings = await UNUserNotificationCenter.Current.GetNotificationSettingsAsync();
        return settings.AuthorizationStatus switch
        {
            UNAuthorizationStatus.Authorized => AccessState.Available,
            UNAuthorizationStatus.Denied => AccessState.Denied,
            UNAuthorizationStatus.Provisional => AccessState.Available,
            UNAuthorizationStatus.Ephemeral => AccessState.Available,
            _ => AccessState.Unknown
        };
    }


    public Task<AccessState> RequestAccess(AccessRequestFlags access)
    {
        var tcs = new TaskCompletionSource<AccessState>();

        UNUserNotificationCenter.Current.RequestAuthorization(
            configuration.UNAuthorizationOptions,
            (approved, error) =>
            {
                if (error != null)
                {
                    tcs.SetException(new Exception(error.Description));
                }
                else
                {
                    var state = approved ? AccessState.Available : AccessState.Denied;
                    tcs.SetResult(state);
                }
            });

        return tcs.Task;
    }


    public async Task<Notification?> GetNotification(int notificationId)
        => (await this.GetPendingNotifications()).FirstOrDefault(x => x.Id == notificationId);


    public Task<IList<Notification>> GetPendingNotifications() => platform.InvokeTaskOnMainThread(async () =>
    {
        var requests = await UNUserNotificationCenter
            .Current
            .GetPendingNotificationRequestsAsync()
            .ConfigureAwait(false);

        var notifications = requests.Select(x => x.FromNative() as Notification).ToList();
        return (IList<Notification>)notifications;
    });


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

        var content = this.GetContent(notification, channel);
        var image = await this.TryCreateImageAttachment(notification).ConfigureAwait(false);
        if (image != null)
            content.Attachments = [.. content.Attachments ?? [], image];

        // a Sender makes it a communication notification (INSendMessageIntent) - the content iOS hands back replaces ours
        var finalContent = await AppleCommunicationNotifications
            .TryApply(notification, content, Path.Combine(platform.Cache.FullName, "shiny-notification-images"), logger)
            .ConfigureAwait(false);

        var request = UNNotificationRequest.FromIdentifier(
            notification.Id.ToString(),
            finalContent,
            this.GetTrigger(notification)
        );
        
        await UNUserNotificationCenter
            .Current
            .AddNotificationRequestAsync(request)
            .ConfigureAwait(false);
    });


    public Task Cancel(CancelScope scope) => platform.InvokeOnMainThreadAsync(() =>
    {
        if (scope == CancelScope.All || scope == CancelScope.Pending)
            UNUserNotificationCenter.Current.RemoveAllPendingNotificationRequests();

        if (scope == CancelScope.All || scope == CancelScope.DisplayedOnly)
            UNUserNotificationCenter.Current.RemoveAllDeliveredNotifications();
    });


    public Task Cancel(int notificationId) => platform.InvokeOnMainThreadAsync(() =>
    {
        var ids = new[] { notificationId.ToString() };

        UNUserNotificationCenter.Current.RemovePendingNotificationRequests(ids);
        UNUserNotificationCenter.Current.RemoveDeliveredNotifications(ids);
    });


    /// <summary>
    /// Copies or downloads <see cref="Notification.ImageUri"/> into the cache and wraps it as an attachment, which iOS
    /// moves into its own store when the request is added. Null (logged) when there is no image or it can't be read.
    /// </summary>
    protected virtual async Task<UNNotificationAttachment?> TryCreateImageAttachment(Notification notification)
    {
        if (notification.ImageUri.IsEmpty())
            return null;

        var directory = Path.Combine(platform.Cache.FullName, "shiny-notification-images");
        var path = await NotificationImages
            .TryStore(notification.ImageUri!, directory, $"{notification.Id}-{Guid.NewGuid():N}", logger)
            .ConfigureAwait(false);

        if (path == null)
            return null;

        var attachment = UNNotificationAttachment.FromIdentifier("shiny-image", NSUrl.FromFilename(path), new UNNotificationAttachmentOptions(), out var error);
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

        if (!notification.Thread.IsEmpty())
            content.ThreadIdentifier = notification.Thread!;

        if (notification.BadgeCount != null)
            content.Badge = notification.BadgeCount.Value;

        if (notification.Payload?.Any() ?? false)
            content.UserInfo = notification.Payload!.ToNsDictionary();

        if (notification is AppleNotification apple)
        {
            content.TargetContentIdentifier = apple.TargetContentIdentifier;
            if (apple.Subtitle != null)
                content.Subtitle = apple.Subtitle;
            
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
        if ((OperatingSystem.IsIOSVersionAtLeast(15) || OperatingSystem.IsMacCatalystVersionAtLeast(15)))
        {
            native.InterruptionLevel = channel.Importance switch
            {
                ChannelImportance.Low => UNNotificationInterruptionLevel.Passive,
                ChannelImportance.High => UNNotificationInterruptionLevel.TimeSensitive,
                ChannelImportance.Critical => UNNotificationInterruptionLevel.Critical,
                _ => UNNotificationInterruptionLevel.Active
            };
        }

        native.CategoryIdentifier = channel.Identifier;
        var useCriticalSound =
            configuration.UNAuthorizationOptions.HasFlag(UNAuthorizationOptions.CriticalAlert) &&
            channel.Importance == ChannelImportance.Critical &&
            UIDevice.CurrentDevice.CheckSystemVersion(12, 0);

        switch (channel.Sound)
        {
            case ChannelSound.High:
                native.Sound = useCriticalSound
                    ? UNNotificationSound.DefaultCriticalSound
                    : UNNotificationSound.Default;
                break;

            case ChannelSound.Default:
                native.Sound = useCriticalSound
                    ? UNNotificationSound.DefaultCriticalSound
                    : UNNotificationSound.Default;
                break;

            case ChannelSound.Custom:
                native.Sound = useCriticalSound
                    ? UNNotificationSound.GetCriticalSound(channel.CustomSoundPath!)
                    : UNNotificationSound.GetSound(channel.CustomSoundPath!);
                break;

            case ChannelSound.None:
                break;
        }
    }


    protected virtual UNNotificationTrigger? GetTrigger(Notification notification)
    {
        UNNotificationTrigger? trigger = null;

        if (notification.Geofence != null)
        {
#if IOS
            var geo = notification.Geofence!;

            trigger = UNLocationNotificationTrigger.CreateTrigger(
                new CLRegion(
                    new CLLocationCoordinate2D(geo.Center!.Latitude, geo.Center!.Longitude),
                    geo.Radius!.TotalMeters,
                    notification.Id.ToString()
                ),
                geo.Repeat
            );
#endif
        }
        else if (notification.ScheduleDate != null)
        {
            // UTC components with their time zone (and calendar) set fire at that absolute instant. Bare local
            // components are "floating" and fire at that wall-clock time in whatever zone the device is in by then
            var dt = notification.ScheduleDate.Value.UtcDateTime;
            trigger = UNCalendarNotificationTrigger.CreateTrigger(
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

                trigger = UNCalendarNotificationTrigger.CreateTrigger(component, true);
            }
        }

        return trigger;
    }


    public async void OnDidReceiveNotificationResponse(UNNotificationResponse response, Action completionHandler)
    {
        var t = response.Notification?.Request?.Trigger;

        if (t == null || t is not UNPushNotificationTrigger)
        {
            // async void - nothing may escape, and the completion handler must always run
            try
            {
                var shiny = response.FromNative();
                await services
                    .RunDelegates<INotificationDelegate>(x => x.OnEntry(shiny), logger)
                    .ConfigureAwait(false);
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
        }
    }


    public void OnWillPresentNotification(UNNotification notification, Action<UNNotificationPresentationOptions> completionHandler)
    {
        var t = notification?.Request?.Trigger;
        if (t == null || t is not UNPushNotificationTrigger)
        {
            platform.InvokeOnMainThread(() =>
                completionHandler.Invoke(configuration.PresentationOptions)
            );
        }
    }
}