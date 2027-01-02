using System.Collections.Concurrent;
using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Runtime;
using Microsoft.Extensions.Logging;

// Android 16 only promotes a notification (status bar chip, always-on display) for an app holding this install-time
// permission - without it setRequestPromotedOngoing is silently ignored
[assembly: UsesPermission("android.permission.POST_PROMOTED_NOTIFICATIONS")]

namespace Shiny.LiveActivities;


/// <summary>
/// The Android implementation. Android has no ActivityKit; the closest equivalent is the Android 16
/// (API 36) "Live Updates" feature — a promoted ongoing notification that also renders as a status bar
/// chip and on the always-on display.
/// </summary>
/// <remarks>
/// On Android 16+ the notification uses <c>Notification.ProgressStyle</c> with
/// <c>setRequestPromotedOngoing</c> and <c>setShortCriticalText</c>. Below 16 it degrades to an ordinary
/// ongoing notification with a progress bar — still useful, just without the chip. There is no push
/// token concept here: an Android "activity" is updated by your app (typically from an FCM data message
/// handled by Shiny.Push), so <see cref="PushToStartToken"/> is always null.
/// <para>A live update is an ordinary notification, so it does not keep the app process alive. An app that keeps
/// working in the background while the activity shows (a BLE sensor, a workout, an upload) can promote the activity
/// with <see cref="StartForeground"/>: a foreground service then runs on the activity's own notification, or the app
/// runs its own service on it through <see cref="GetNotificationId"/> and <see cref="GetNotification(string)"/>.</para>
/// </remarks>
public class LiveActivityManager(
    IServiceProvider services,
    AndroidPlatform platform,
    LiveActivityOptions options,
    ILogger<LiveActivityManager> logger
) : ILiveActivityManager
{
    /// <summary>The notification channel live activities are posted to.</summary>
    public const string ChannelId = "shiny_live_activities";

    const string PreferencesName = "shiny_live_activities";
    const int FirstNotificationId = 8100;

    // Activities outlive the process (the notification stays up), so they're kept in SharedPreferences - activity id
    // -> "notificationId|kind" - and reloaded on first use, keeping only those whose notification is still showing.
    readonly object loadSync = new();
    ConcurrentDictionary<string, TrackedActivity>? loaded;
    int nextNotificationId = FirstNotificationId;

    // foreground service state - see StartForeground
    readonly object foregroundSync = new();
    readonly ForegroundQueue foreground = new();
    readonly Dictionary<string, ForegroundService> foregroundTypes = new();
    LiveActivityForegroundService? service;
    TaskCompletionSource<bool>? serviceStarting;

    ConcurrentDictionary<string, TrackedActivity> activities
    {
        get
        {
            if (this.loaded != null)
                return this.loaded;

            lock (this.loadSync)
                return this.loaded ??= this.Load();
        }
    }


    /// <inheritdoc />
    public bool IsSupported => OperatingSystem.IsAndroidVersionAtLeast(26);

    /// <summary>Always null — Android live updates are driven by the app, not by a dedicated push token.</summary>
    public string? PushToStartToken => null;


    /// <inheritdoc />
    public Task<AccessState> GetCurrentAccess()
    {
        if (!this.IsSupported)
            return Task.FromResult(AccessState.NotSupported);

        if (!OperatingSystem.IsAndroidVersionAtLeast(33))
            return Task.FromResult(AccessState.Available);

        return Task.FromResult(platform.GetCurrentPermissionStatus(Manifest.Permission.PostNotifications));
    }


    /// <inheritdoc />
    public async Task<AccessState> RequestAccess(CancellationToken cancelToken = default)
    {
        if (!this.IsSupported)
            return AccessState.NotSupported;

        if (!OperatingSystem.IsAndroidVersionAtLeast(33))
            return AccessState.Available;

        return await platform
            .RequestAccess(Manifest.Permission.PostNotifications)
            .ConfigureAwait(false);
    }


    /// <inheritdoc />
    public IReadOnlyList<LiveActivity> GetAll()
        => this.activities.Values
            .Select(x => new LiveActivity(x.Id, x.State))
            .ToList();


    /// <inheritdoc />
    public Task<LiveActivity> Start(LiveActivityRequest request, CancellationToken cancelToken = default)
    {
        // ChannelId is validated but otherwise ignored - Android has no broadcast channels, so a channel maps to an
        // FCM topic the app subscribes to and updates from its push delegate
        request.Validate();
        this.AssertSupported();
        this.EnsureChannel();

        // loaded first: restoring the previous run's activities moves nextNotificationId past their notifications
        var activities = this.activities;
        var tracked = new TrackedActivity(
            Guid.NewGuid().ToString(),
            this.NextNotificationId(),
            request.Kind
        );
        activities[tracked.Id] = tracked;
        this.Save(tracked);

        this.Post(tracked, request.Content, ongoing: true);
        logger.LogDebug("Live activity {ActivityId} started", tracked.Id);

        var activity = new LiveActivity(tracked.Id, LiveActivityState.Active);
        return this.Notify(x => x.OnStarted(activity)).ContinueWith(_ => activity, cancelToken);
    }


    /// <inheritdoc />
    public Task Update(string activityId, LiveActivityContent content, LiveActivityAlert? alert = null, CancellationToken cancelToken = default)
    {
        if (!this.activities.TryGetValue(activityId, out var tracked))
        {
            logger.LogWarning("No live activity found with id {ActivityId}", activityId);
            return Task.CompletedTask;
        }

        this.Post(tracked, content, ongoing: true, alert);
        return Task.CompletedTask;
    }


    /// <inheritdoc />
    public Task End(string activityId, LiveActivityContent? content = null, DateTimeOffset? dismissAt = null, CancellationToken cancelToken = default)
    {
        if (!this.activities.TryRemove(activityId, out var tracked))
            return Task.CompletedTask;

        this.Forget(activityId);

        // the service lets go of the notification first (detach - it stays on screen), so the summary posted below
        // is an ordinary, dismissible notification
        this.ReleaseForeground(activityId);
        TimeSpan? remaining = dismissAt is { } at ? at - DateTimeOffset.UtcNow : null;

        if (remaining is { } r && r <= TimeSpan.Zero)
        {
            // it should go now
            this.Cancel(tracked);
        }
        else if (content == null)
        {
            // keep what is on screen, as a dismissible ended notification (removed at dismissAt when given)
            this.EndInPlace(tracked, remaining);
        }
        else
        {
            // Leave a dismissible summary behind, exactly like iOS keeps an ended activity on screen.
            this.Post(tracked, content, ongoing: false, timeout: remaining);
        }

        var activity = new LiveActivity(activityId, LiveActivityState.Ended);
        return this.Notify(x => x.OnStateChanged(activity));
    }


    /// <inheritdoc />
    public Task EndAll(CancellationToken cancelToken = default)
    {
        lock (this.foregroundSync)
            this.StopServiceLocked(removeNotification: true);

        foreach (var tracked in this.activities.Values)
            this.Cancel(tracked);

        this.activities.Clear();
        this.Preferences?.Edit()?.Clear()?.Apply();
        return Task.CompletedTask;
    }


    /// <summary>
    /// The id of the Android notification an activity is posted as, or null when there is no such activity. Activities
    /// restored from a previous run keep their id. Use it to run your own foreground service on the activity's
    /// notification (<c>StartForeground(id, GetNotification(activityId), type)</c>) instead of showing a second one -
    /// or let Shiny do that with <see cref="StartForeground"/>.
    /// </summary>
    /// <param name="activityId">The <see cref="LiveActivity.Id"/>.</param>
    public int? GetNotificationId(string activityId)
        => this.activities.TryGetValue(activityId, out var tracked) ? tracked.NotificationId : null;


    /// <summary>
    /// The notification currently posted for an activity - the last one this process built, or for an activity
    /// restored from a previous run, the one Android is showing. Null when there is no such activity or its
    /// notification is gone. Don't modify it; post changes through <see cref="ILiveActivityManager.Update"/>.
    /// </summary>
    /// <param name="activityId">The <see cref="LiveActivity.Id"/>.</param>
    public Notification? GetNotification(string activityId)
        => this.activities.TryGetValue(activityId, out var tracked) ? this.GetNotification(tracked) : null;


    /// <summary>
    /// The activity whose notification the foreground service is running on, or null when the service isn't running.
    /// </summary>
    public string? ForegroundActivityId
    {
        get
        {
            lock (this.foregroundSync)
                return this.service == null ? null : this.foreground.Holder;
        }
    }


    /// <summary>
    /// Keeps the app process alive while the activity runs: starts a foreground service that uses the activity's own
    /// notification (same id - no second notification). Updates keep going to that notification. When the activity
    /// ends the service detaches from it, so the final summary stays on screen and can be dismissed;
    /// <see cref="ILiveActivityManager.EndAll"/> stops the service too.
    /// </summary>
    /// <remarks>
    /// <para>A service has one notification. With several promoted activities it runs on the first one promoted; the
    /// rest wait in order and the service moves onto the next when that one ends or is released with
    /// <see cref="StopForeground"/>.</para>
    /// <para>On Android 10+ <paramref name="serviceType"/> must be declared on
    /// <see cref="LiveActivityForegroundService.JavaName"/> (<c>com.shiny.liveactivities.LiveActivityForegroundService</c>)
    /// in the app manifest, with its FOREGROUND_SERVICE_* permission on Android 14+ (Shiny declares FOREGROUND_SERVICE
    /// itself); Android 14+ also needs a type other than <c>None</c>, and checks the type's own runtime prerequisites
    /// (connectedDevice needs a Bluetooth/UWB/NFC permission granted, location needs location access...).</para>
    /// <para>Android 12+ does not let an app start a foreground service from the background, so call this while the
    /// app is visible. Nothing throws: a missing declaration, a background start or any other refusal is logged and
    /// the result is false - the activity keeps showing as an ordinary notification.</para>
    /// </remarks>
    /// <param name="activityId">An active activity's <see cref="LiveActivity.Id"/>.</param>
    /// <param name="serviceType">The foreground service type(s) to run as - declared in the manifest.</param>
    /// <param name="cancelToken">Stops waiting for the service to start.</param>
    /// <returns>True when the service is running on this activity (or it is promoted and waiting behind another).</returns>
    public async Task<bool> StartForeground(string activityId, ForegroundService serviceType, CancellationToken cancelToken = default)
    {
        if (!this.IsSupported)
            return false;

        if (!this.activities.TryGetValue(activityId, out var tracked) || tracked.State != LiveActivityState.Active)
        {
            logger.LogWarning("No active live activity found with id {ActivityId} to start in the foreground", activityId);
            return false;
        }

        var problem = this.CheckCanStartForeground(serviceType);
        if (problem != null)
        {
            logger.LogWarning("Live activity {ActivityId} can't start in the foreground - {Problem}", activityId, problem);
            return false;
        }

        Task<bool> waiting;
        lock (this.foregroundSync)
        {
            this.foregroundTypes[activityId] = serviceType;
            var becameHolder = this.foreground.Add(activityId);

            if (this.serviceStarting != null)
                waiting = this.serviceStarting.Task; // the start in flight puts the holder in the foreground
            else if (!becameHolder)
                return true; // already holding the service, or waiting behind the activity that is
            else if (this.service != null)
                return this.HoldLocked(this.service);
            else
                waiting = this.StartServiceLocked();
        }

        try
        {
            var started = await waiting.WaitAsync(TimeSpan.FromSeconds(10), cancelToken).ConfigureAwait(false);
            return started && this.IsPromoted(activityId);
        }
        catch (TimeoutException)
        {
            logger.LogWarning("The live activity foreground service did not start");
            lock (this.foregroundSync)
            {
                // still not started: nothing is holding, so nothing stays promoted (a late start finds an empty queue and stops)
                if (this.serviceStarting?.Task == waiting)
                {
                    this.serviceStarting = null;
                    this.foreground.Clear();
                    this.foregroundTypes.Clear();
                }
            }
            return false;
        }
    }


    /// <summary>
    /// Takes an activity out of the foreground without ending it - it keeps showing as an ordinary live update. When
    /// the service was running on it, it moves onto the next promoted activity, or stops when there is none.
    /// </summary>
    /// <param name="activityId">The <see cref="LiveActivity.Id"/>.</param>
    public void StopForeground(string activityId) => this.ReleaseForeground(activityId);


    /// <summary>
    /// Builds the native notification for an activity. Override to customize the look — actions, custom
    /// layouts, icons — while keeping the lifecycle handling here.
    /// </summary>
    /// <param name="content">The content being rendered.</param>
    /// <param name="ongoing">Whether the activity is still running.</param>
    /// <param name="alert">Alert text, when the update should be noisy.</param>
    protected virtual Notification.Builder CreateBuilder(LiveActivityContent content, bool ongoing, LiveActivityAlert? alert)
    {
        var builder = new Notification.Builder(platform.AppContext, ChannelId)
            .SetSmallIcon(platform.GetNotificationIconResource())
            .SetContentTitle(alert?.Title ?? content.Title)
            .SetContentText(alert?.Body ?? content.Body)
            .SetOngoing(ongoing)
            .SetOnlyAlertOnce(alert == null)!;

        if (platform.AppContext.PackageName is { } packageName)
        {
            var launch = platform.AppContext.PackageManager?.GetLaunchIntentForPackage(packageName);
            if (launch != null)
            {
                builder.SetContentIntent(PendingIntent.GetActivity(
                    platform.AppContext,
                    0,
                    launch,
                    PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable
                ));
            }
        }

        this.ApplyProgress(builder, content, ongoing);
        return builder;
    }


    void ApplyProgress(Notification.Builder builder, LiveActivityContent content, bool ongoing)
    {
        var progress = content.Progress;

        if (OperatingSystem.IsAndroidVersionAtLeast(36))
        {
            // Android 16 Live Updates: the status bar chip + always-on display treatment.
            if (ongoing)
                this.TryRequestPromotedOngoing(builder);

            if (content.ShortStatus is { } shortStatus)
                builder.SetShortCriticalText(shortStatus);

            if (progress is not null)
            {
                var style = new Notification.ProgressStyle();
                style.SetProgress(ToPercent(progress));
                style.SetProgressIndeterminate(progress.Indeterminate);
                builder.SetStyle(style);
            }
        }
        else if (progress is not null)
        {
            builder.SetProgress(100, ToPercent(progress), progress.Indeterminate);
        }
    }


    // Notification.Builder.setRequestPromotedOngoing (API 36) is invoked through JNI so the package doesn't depend on
    // a binding that has it (.NET for Android 36 didn't). The preview name was requestPromotedOngoing - the shipped
    // Android 16 method is setRequestPromotedOngoing, which is what is looked up. Without it the notification still
    // posts — it just doesn't get the status bar chip.
    void TryRequestPromotedOngoing(Notification.Builder builder)
    {
        try
        {
            var cls = JNIEnv.GetObjectClass(builder.Handle);
            var method = JNIEnv.GetMethodID(cls, "setRequestPromotedOngoing", "(Z)Landroid/app/Notification$Builder;");
            if (method != IntPtr.Zero)
                JNIEnv.CallObjectMethod(builder.Handle, method, new JValue(true));
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "setRequestPromotedOngoing is unavailable - the live activity will post without the status bar chip");
        }
    }


    void Post(TrackedActivity tracked, LiveActivityContent content, bool ongoing, LiveActivityAlert? alert = null, TimeSpan? timeout = null)
    {
        var builder = this.CreateBuilder(content, ongoing, alert);
        if (timeout is { } t)
            builder.SetTimeoutAfter((long)t.TotalMilliseconds);

        var notification = builder.Build();
        this.NotificationManager?.Notify(tracked.NotificationId, notification);
        tracked.Current = notification;
        tracked.State = ongoing ? LiveActivityState.Active : LiveActivityState.Ended;
    }


    // End without new content: the notification on screen is rebuilt as it is, just no longer ongoing
    void EndInPlace(TrackedActivity tracked, TimeSpan? timeout)
    {
        var manager = this.NotificationManager;
        var showing = manager?
            .GetActiveNotifications()?
            .FirstOrDefault(x => x.Id == tracked.NotificationId)?
            .Notification;

        if (manager == null || showing == null)
        {
            tracked.State = LiveActivityState.Dismissed;
            return;
        }

        var builder = Notification.Builder
            .RecoverBuilder(platform.AppContext, showing)
            .SetOngoing(false)!;

        if (timeout is { } t)
            builder.SetTimeoutAfter((long)t.TotalMilliseconds);

        // the recovered notification carries the flags it was showing with - one the foreground service held has
        // foreground/no-clear flags, and an ended activity has to be dismissible
        var notification = builder.Build();
        notification.Flags &= ~(NotificationFlags.ForegroundService | NotificationFlags.NoClear);
        manager.Notify(tracked.NotificationId, notification);
        tracked.Current = notification;
        tracked.State = LiveActivityState.Ended;
    }


    // An ended activity is forgotten but its summary can stay on screen, and after a restart the counter starts over -
    // never reuse an id that is still showing, or the new activity silently replaces that notification
    int NextNotificationId()
    {
        var showing = (this.NotificationManager?.GetActiveNotifications() ?? [])
            .Select(x => x.Id)
            .ToHashSet();

        int id;
        do
        {
            id = Interlocked.Increment(ref this.nextNotificationId);
        }
        while (showing.Contains(id));

        return id;
    }


    ISharedPreferences? Preferences
        => platform.AppContext.GetSharedPreferences(PreferencesName, FileCreationMode.Private);


    void Save(TrackedActivity tracked)
        => this.Preferences?
            .Edit()?
            .PutString(tracked.Id, $"{tracked.NotificationId}|{tracked.Kind}")?
            .Apply();


    void Forget(string activityId)
        => this.Preferences?.Edit()?.Remove(activityId)?.Apply();


    ConcurrentDictionary<string, TrackedActivity> Load()
    {
        var result = new ConcurrentDictionary<string, TrackedActivity>();
        try
        {
            var prefs = this.Preferences;
            var saved = prefs?.All;
            if (prefs == null || saved == null || saved.Count == 0)
                return result;

            // only notifications still on screen are still activities - a reboot or the user dismissing an ended one
            // takes them away
            // only this module's notifications - another module may have posted under the same id
            var showing = (this.NotificationManager?.GetActiveNotifications() ?? [])
                .Where(x => x.Notification?.ChannelId == ChannelId)
                .GroupBy(x => x.Id)
                .ToDictionary(x => x.Key, x => x.First().Notification!);

            var editor = prefs.Edit()!;
            foreach (var (id, value) in saved.Select(x => (x.Key, x.Value?.ToString())))
            {
                var parts = value?.Split('|', 2);
                var notificationId = parts is { Length: 2 } && Int32.TryParse(parts[0], out var n) ? n : (int?)null;

                if (notificationId is { } nid && showing.TryGetValue(nid, out var notification))
                {
                    var ongoing = (notification.Flags & NotificationFlags.OngoingEvent) != 0;
                    result[id] = new TrackedActivity(id, nid, String.IsNullOrEmpty(parts![1]) ? null : parts[1])
                    {
                        State = ongoing ? LiveActivityState.Active : LiveActivityState.Ended
                    };
                    this.nextNotificationId = Math.Max(this.nextNotificationId, nid);
                }
                else
                {
                    editor.Remove(id);
                }
            }
            editor.Apply();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not restore the live activities from a previous run");
        }
        return result;
    }


    Notification? GetNotification(TrackedActivity tracked)
        => tracked.Current ?? this.NotificationManager?
            .GetActiveNotifications()?
            .FirstOrDefault(x => x.Id == tracked.NotificationId && x.Notification?.ChannelId == ChannelId)?
            .Notification;


    bool IsPromoted(string activityId)
    {
        lock (this.foregroundSync)
            return this.foreground.Contains(activityId);
    }


    // foreground service ------------------------------------------------------------------------------------------


    // startService, not startForegroundService: a service started with the latter must reach the foreground within
    // seconds or Android kills the process, and the activity it is for may be gone (or Android may refuse the type) by
    // the time it runs. A plain start is only allowed while the app is in the foreground - which Android 12+ demands of
    // a foreground service start anyway.
    Task<bool> StartServiceLocked()
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        this.serviceStarting = tcs;
        LiveActivityForegroundService.SetOwner(this);

        try
        {
            var intent = new Intent(platform.AppContext, typeof(LiveActivityForegroundService));
            platform.AppContext.StartService(intent);
        }
        catch (Exception ex)
        {
            // BackgroundServiceStartNotAllowedException (Android 12+) / IllegalStateException (8+): the app is in the background
            logger.LogWarning(ex, "The live activity foreground service could not be started - Android only allows it while the app is in the foreground");
            this.serviceStarting = null;
            this.foreground.Clear();
            this.foregroundTypes.Clear();
            tcs.TrySetResult(false);
        }
        return tcs.Task;
    }


    internal void OnServiceStarted(LiveActivityForegroundService started)
    {
        lock (this.foregroundSync)
        {
            var tcs = this.serviceStarting;
            this.serviceStarting = null;

            if (this.service == started)
            {
                // a repeat start of the running service - it is already holding
                tcs?.TrySetResult(true);
                return;
            }

            this.service = started;
            var held = this.HoldLocked(started);
            tcs?.TrySetResult(held);
        }
    }


    internal void OnServiceTimedOut(LiveActivityForegroundService timedOut, int serviceType)
    {
        lock (this.foregroundSync)
        {
            logger.LogWarning("The live activity foreground service timed out (type {Type}) - Android's time limit for it was reached; the activities keep showing as ordinary notifications", serviceType);
            if (this.service == timedOut)
            {
                this.StopServiceLocked(removeNotification: false);
            }
            else
            {
                timedOut.Release(false);
                timedOut.StopSelf();
            }
        }
    }


    internal void OnServiceDestroyed(LiveActivityForegroundService destroyed)
    {
        lock (this.foregroundSync)
        {
            if (this.service != destroyed)
                return;

            this.service = null;
            this.foreground.Clear();
            this.foregroundTypes.Clear();
        }
    }


    // Puts the service in the foreground with the holder's notification. A holder whose notification is gone can't be
    // held, so the next one takes over; false (and the service stopped) when none is left or Android refuses.
    bool HoldLocked(LiveActivityForegroundService running)
    {
        var holder = this.NextHoldableLocked();
        if (holder == null)
        {
            this.StopServiceLocked(removeNotification: false);
            return false;
        }

        var (tracked, notification) = holder.Value;
        try
        {
            running.Hold(tracked.NotificationId, notification, this.foregroundTypes[tracked.Id]);
            logger.LogDebug("Live activity {ActivityId} is holding the foreground service", tracked.Id);
            return true;
        }
        catch (Exception ex)
        {
            // ForegroundServiceStartNotAllowedException (Android 12+, the app is in the background),
            // MissingForegroundServiceTypeException / SecurityException (Android 14+, the type isn't declared or its
            // runtime prerequisite - e.g. a Bluetooth permission for connectedDevice - isn't granted)
            logger.LogWarning(ex, "Android refused to put live activity {ActivityId} in the foreground", tracked.Id);
            this.StopServiceLocked(removeNotification: false);
            return false;
        }
    }


    (TrackedActivity Tracked, Notification Notification)? NextHoldableLocked()
    {
        var candidate = this.foreground.Holder;
        while (candidate != null)
        {
            var tracked = this.activities.TryGetValue(candidate, out var t) && t.State == LiveActivityState.Active ? t : null;
            var notification = tracked == null ? null : this.GetNotification(tracked);
            if (tracked != null && notification != null)
                return (tracked, notification);

            this.foreground.Remove(candidate);
            this.foregroundTypes.Remove(candidate);
            candidate = this.foreground.Holder;
        }
        return null;
    }


    // Takes an activity out of the foreground. When it was the holder the service detaches from its notification -
    // which stays on screen as an ordinary notification - and moves onto the next promoted activity, or stops.
    void ReleaseForeground(string activityId)
    {
        lock (this.foregroundSync)
        {
            if (!this.foreground.Contains(activityId))
                return;

            var wasHolder = this.foreground.Remove(activityId);
            this.foregroundTypes.Remove(activityId);

            // a waiting activity just leaves the queue; a service still starting holds whoever is first when it runs
            var running = this.service;
            if (!wasHolder || running == null)
                return;

            if (this.foreground.Holder == null)
            {
                this.StopServiceLocked(removeNotification: false);
                return;
            }

            // detach before moving: a startForeground onto another id would have Android cancel this notification
            try
            {
                running.Release(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not take the live activity foreground service off {ActivityId}", activityId);
            }
            this.HoldLocked(running);
        }
    }


    void StopServiceLocked(bool removeNotification)
    {
        this.foreground.Clear();
        this.foregroundTypes.Clear();

        var running = this.service;
        this.service = null;
        if (running == null)
            return;

        try
        {
            running.Release(removeNotification);
            running.StopSelf();
            logger.LogDebug("Live activity foreground service stopped");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not stop the live activity foreground service");
        }
    }


    // foregroundServiceType bits and the permission Android 14+ requires for each (shortService needs none)
    static readonly (int Bit, string? Permission)[] serviceTypePermissions =
    [
        (0x1, "android.permission.FOREGROUND_SERVICE_DATA_SYNC"),
        (0x2, "android.permission.FOREGROUND_SERVICE_MEDIA_PLAYBACK"),
        (0x4, "android.permission.FOREGROUND_SERVICE_PHONE_CALL"),
        (0x8, "android.permission.FOREGROUND_SERVICE_LOCATION"),
        (0x10, "android.permission.FOREGROUND_SERVICE_CONNECTED_DEVICE"),
        (0x20, "android.permission.FOREGROUND_SERVICE_MEDIA_PROJECTION"),
        (0x40, "android.permission.FOREGROUND_SERVICE_CAMERA"),
        (0x80, "android.permission.FOREGROUND_SERVICE_MICROPHONE"),
        (0x100, "android.permission.FOREGROUND_SERVICE_HEALTH"),
        (0x200, "android.permission.FOREGROUND_SERVICE_REMOTE_MESSAGING"),
        (0x400, "android.permission.FOREGROUND_SERVICE_SYSTEM_EXEMPTED"),
        (0x800, null),
        (0x2000, "android.permission.FOREGROUND_SERVICE_MEDIA_PROCESSING"),
        (0x40000000, "android.permission.FOREGROUND_SERVICE_SPECIAL_USE")
    ];


    // What Android would refuse the start for, checked up front: the manifest, not the runtime prerequisites
    string? CheckCanStartForeground(ForegroundService serviceType)
    {
        if (!platform.IsInManifest("android.permission.FOREGROUND_SERVICE"))
            return "the app manifest is missing the FOREGROUND_SERVICE permission";

        // below Android 10 a foreground service has no type
        if (!OperatingSystem.IsAndroidVersionAtLeast(29))
            return null;

        var requested = (int)serviceType;
        if (requested == 0 && OperatingSystem.IsAndroidVersionAtLeast(34))
            return $"Android 14+ requires a foreground service type - pass the type declared for {LiveActivityForegroundService.JavaName} in the app manifest";

        var declared = this.GetDeclaredServiceType();
        if (requested != -1 && (declared & requested) != requested)
            return $"foreground service type {serviceType} is not declared on {LiveActivityForegroundService.JavaName} in the app manifest (android:foregroundServiceType)";

        if (requested == -1 && declared == 0 && OperatingSystem.IsAndroidVersionAtLeast(34))
            return $"no android:foregroundServiceType is declared on {LiveActivityForegroundService.JavaName} in the app manifest";

        if (!OperatingSystem.IsAndroidVersionAtLeast(34))
            return null;

        var effective = requested == -1 ? declared : requested;
        var missing = serviceTypePermissions
            .Where(x => (effective & x.Bit) != 0 && x.Permission != null && !platform.IsInManifest(x.Permission))
            .Select(x => x.Permission!)
            .ToList();

        return missing.Count == 0
            ? null
            : $"foreground service type {serviceType} needs {String.Join(", ", missing)} in the app manifest on Android 14+";
    }


    int GetDeclaredServiceType()
    {
        try
        {
            var context = platform.AppContext;
            var component = new ComponentName(context.PackageName!, LiveActivityForegroundService.JavaName);
            var pm = context.PackageManager!;

            ServiceInfo? info;
            if (OperatingSystem.IsAndroidVersionAtLeast(33))
            {
                info = pm.GetServiceInfo(component, PackageManager.ComponentInfoFlags.Of(0));
            }
            else
            {
#pragma warning disable CA1422
                info = pm.GetServiceInfo(component, (PackageInfoFlags)0);
#pragma warning restore CA1422
            }
            return info == null || !OperatingSystem.IsAndroidVersionAtLeast(29) ? 0 : (int)info.ForegroundServiceType;
        }
        catch (PackageManager.NameNotFoundException)
        {
            return 0;
        }
    }


    void Cancel(TrackedActivity tracked)
    {
        this.NotificationManager?.Cancel(tracked.NotificationId);
        tracked.State = LiveActivityState.Dismissed;
    }


    void EnsureChannel()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26))
            return;

        var manager = this.NotificationManager;
        if (manager == null)
            return;

        // Deliberately not skipped when the channel already exists. Android treats a repeat
        // createNotificationChannel with the same id as an update of the name and description - which is
        // how a localized string that shipped after first launch ever reaches the user's settings screen.
        // Importance and sound are ignored on that path: once the channel exists those belong to the user,
        // which is also why neither is an option here.
        //
        // Importance must be at least Default or Android 16 will refuse to promote the notification.
        var channel = new NotificationChannel(ChannelId, options.ChannelName, NotificationImportance.Default);
        channel.Description = options.ChannelDescription;
        manager.CreateNotificationChannel(channel);
    }


    NotificationManager? NotificationManager
        => platform.AppContext.GetSystemService(Context.NotificationService) as NotificationManager;


    Task Notify(Func<ILiveActivityDelegate, Task> execute)
        => services.RunDelegates(execute, logger);


    void AssertSupported()
    {
        if (!this.IsSupported)
            throw new NotSupportedException("Live activities require Android 8.0 or later - check ILiveActivityManager.IsSupported first");
    }


    static int ToPercent(LiveActivityProgress progress)
    {
        if (progress.Value is { } value)
            return (int)Math.Clamp(value * 100, 0, 100);

        if (progress is { Start: { } start, End: { } end } && end > start)
        {
            var elapsed = (DateTimeOffset.UtcNow - start).TotalSeconds;
            var total = (end - start).TotalSeconds;
            return (int)Math.Clamp(elapsed / total * 100, 0, 100);
        }
        return 0;
    }


    class TrackedActivity(string id, int notificationId, string? kind)
    {
        public string Id { get; } = id;
        public int NotificationId { get; } = notificationId;
        public string? Kind { get; } = kind;
        public LiveActivityState State { get; set; } = LiveActivityState.Active;

        // the notification last posted by this process - null for an activity restored from a previous run
        public Notification? Current { get; set; }
    }
}
