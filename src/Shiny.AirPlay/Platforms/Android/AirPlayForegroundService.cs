using System.ComponentModel;
using Android.App;
using Android.Content;
using Android.Content.PM;
using AndroidX.Core.App;

namespace Shiny.AirPlay;


/// <summary>
/// Keeps the process in the foreground while AirPlay is sending or receiving. Not for app use - it is declared
/// here so it merges into the manifest; <see cref="AndroidAirPlayPlatform"/> starts, retypes and stops it.
/// </summary>
/// <remarks>
/// <para>The type follows the work that is held: <c>mediaPlayback</c> while sending or receiving, plus
/// <c>mediaProjection</c> while system audio is being captured. On Android 14+ the projection type may only be
/// claimed after the user granted MediaProjection consent and must be claimed before
/// <c>getMediaProjection</c>, which is why the capture code takes its background work handle in between.
/// When the set of held work changes, <c>startForeground</c> is called again with the new type mask.</para>
/// <para>The service never decides anything itself: it reads the current state from the platform, so a start,
/// stop and retype that race each other always settle on whatever is held now.</para>
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
[Android.App.Service(
    Enabled = true,
    Exported = false,
    ForegroundServiceType = ForegroundService.TypeMediaPlayback | ForegroundService.TypeMediaProjection
)]
public class AirPlayForegroundService : ShinyAndroidForegroundService
{
    static readonly object gate = new();
    static AirPlayForegroundService? instance;
    static TaskCompletionSource? ready;
    static AndroidAirPlayPlatform? owner;

    ForegroundService? appliedType;
    string? appliedText;


    /// <summary>
    /// Brings the service in line with the work the platform holds - starts it, retypes it or stops it. The task
    /// completes once the service is in the foreground with the current type (or stopped).
    /// </summary>
    internal static Task Sync(AndroidAirPlayPlatform platform)
    {
        lock (gate)
        {
            owner = platform;

            if (instance != null)
            {
                var running = instance;
                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                platform.Platform.InvokeOnMainThread(() => running.SyncOnMainThread(tcs));
                return tcs.Task;
            }

            if (!platform.GetForegroundState().IsActive)
                return Task.CompletedTask;

            if (ready == null)
            {
                ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                try
                {
                    // stopWithTask: false - the platform's handles outlive the task, and BackgroundReceiving means
                    // the receiver keeps going when the user swipes the app away
                    platform.Platform.StartService(typeof(AirPlayForegroundService), stopWithTask: false);
                }
                catch (Exception ex)
                {
                    // ForegroundServiceStartNotAllowedException (Android 12+) when the app is in the background
                    var failed = ready;
                    ready = null;
                    failed.TrySetException(new AirPlayException("The AirPlay foreground service could not be started - Android only allows it while the app is in the foreground", ex));
                    return failed.Task;
                }
            }
            return ready.Task;
        }
    }


    static AirPlayForegroundState CurrentState()
        => Volatile.Read(ref owner)?.GetForegroundState() ?? AirPlayForegroundState.Create(0, 0, 0);


    protected override ForegroundService StartForegroundServiceType => CurrentState().Type;


    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        base.OnStartCommand(intent, flags, startId);

        // the work this service stood for dies with the process, so a restart after a kill has nothing to do
        return StartCommandResult.NotSticky;
    }


    protected override void Start(Intent? intent)
    {
        try
        {
            base.Start(intent);
        }
        catch (Exception ex)
        {
            this.Logger.ForegroundServiceStartFailed(ex);

            TaskCompletionSource? waiting;
            lock (gate)
            {
                waiting = ready;
                ready = null;
            }
            waiting?.TrySetException(new AirPlayException("The AirPlay foreground service could not start. Check FOREGROUND_SERVICE, FOREGROUND_SERVICE_MEDIA_PLAYBACK and (for system audio) FOREGROUND_SERVICE_MEDIA_PROJECTION in the manifest", ex));

            // startForegroundService() demands a startForeground() within seconds or the process is killed, so
            // fall back to plain media playback; the capture that asked for more releases its handle and the next
            // Sync settles the type or stops the service
            if (this.TryStartForeground(PlaybackType()))
            {
                lock (gate)
                    instance = this;
            }
            else
            {
                this.StopSelf();
            }
        }
    }


    protected override void OnStart(Intent? intent)
    {
        TaskCompletionSource? waiting;
        lock (gate)
        {
            instance = this;
            waiting = ready;
            ready = null;
        }

        // base.Start already promoted with the current type; applying again is a no-op unless the work changed
        // in between, and stops the service if everything was released before it got here
        this.appliedType = null;
        this.SyncOnMainThread(waiting);
    }


    protected override void OnStop()
    {
        lock (gate)
        {
            if (instance == this)
                instance = null;
        }
        this.appliedType = null;
        this.appliedText = null;

        // work begun while this was stopping needs a service again
        var platform = Volatile.Read(ref owner);
        if (platform != null && platform.GetForegroundState().IsActive)
            platform.SyncForegroundService();
    }


    public override void OnDestroy()
    {
        lock (gate)
        {
            if (instance == this)
                instance = null;
        }
        base.OnDestroy();
    }


    protected override NotificationCompat.Builder CreateNotificationBuilder()
    {
        var state = CurrentState();
        var builder = base
            .CreateNotificationBuilder()
            .SetContentTitle("AirPlay")!
            .SetContentText(state.Text)!
            .SetCategory(NotificationCompat.CategoryService)!;

        var launch = this.PackageManager?.GetLaunchIntentForPackage(this.PackageName!);
        if (launch != null)
        {
            var pending = PendingIntent.GetActivity(this, 0, launch, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
            builder.SetContentIntent(pending);
        }
        return builder;
    }


    void SyncOnMainThread(TaskCompletionSource? tcs)
    {
        var state = CurrentState();
        if (!state.IsActive)
        {
            this.Logger.ForegroundServiceIdle();
            this.Stop();
            tcs?.TrySetResult();
        }
        else if (state.Type == this.appliedType && state.Text == this.appliedText)
        {
            tcs?.TrySetResult();
        }
        else
        {
            try
            {
                this.StartForeground(state);
                tcs?.TrySetResult();
            }
            catch (Exception ex)
            {
                this.Logger.ForegroundServiceUpdateFailed((int)state.Type, ex);
                tcs?.TrySetException(new AirPlayException($"The AirPlay foreground service could not switch to type {state.Type}. On Android 14+ mediaProjection needs FOREGROUND_SERVICE_MEDIA_PROJECTION and MediaProjection consent first", ex));
            }
        }
    }


    void StartForeground(AirPlayForegroundState state)
    {
        var notification = this.CreateNotificationBuilder().Build()!;
        notification.Flags |= NotificationFlags.ForegroundService;
        ServiceCompat.StartForeground(this, this.NotificationId, notification, (int)state.Type);

        this.appliedType = state.Type;
        this.appliedText = state.Text;
        this.Logger.ForegroundServiceUpdated((int)state.Type, state.Text);
    }


    bool TryStartForeground(ForegroundService type)
    {
        try
        {
            var state = CurrentState() with { Type = type };
            this.StartForeground(state);
            return true;
        }
        catch (Exception ex)
        {
            this.Logger.ForegroundServiceStartFailed(ex);
            return false;
        }
    }


    static ForegroundService PlaybackType()
        => OperatingSystem.IsAndroidVersionAtLeast(29) ? ForegroundService.TypeMediaPlayback : default;
}


/// <summary>What the AirPlay foreground service should currently look like.</summary>
internal readonly record struct AirPlayForegroundState(bool IsActive, ForegroundService Type, string Text)
{
    public static AirPlayForegroundState Create(int sending, int capturing, int receiving)
    {
        // typed foreground services start at API 29; below that the type is ignored. Never TypeNone on 29+, which
        // means "every type in the manifest" - mediaProjection without consent is a SecurityException on 34+
        ForegroundService type = default;
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            type = ForegroundService.TypeMediaPlayback;
            if (capturing > 0)
                type |= ForegroundService.TypeMediaProjection;
        }

        var text = capturing > 0
            ? "Streaming this device's audio to AirPlay"
            : sending > 0
                ? "Streaming to AirPlay"
                : "AirPlay receiver is on";

        return new AirPlayForegroundState(sending + capturing + receiving > 0, type, text);
    }
}
