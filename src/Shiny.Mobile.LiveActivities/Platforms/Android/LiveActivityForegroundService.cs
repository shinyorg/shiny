using System.ComponentModel;
using Android.App;
using Android.Content;
using Android.Content.PM;
using AndroidX.Core.App;

// the base permission every foreground service needs - the type-specific FOREGROUND_SERVICE_* one is the app's to declare
[assembly: UsesPermission(Android.Manifest.Permission.ForegroundService)]

namespace Shiny.LiveActivities;


/// <summary>
/// The foreground service behind <see cref="LiveActivityManager.StartForeground"/>. It does no work itself: it holds
/// the app process in the foreground with a live activity's <em>own</em> notification (same id, so there is never a
/// second notification), and <see cref="LiveActivityManager"/> moves, releases and stops it. Not for app use - it is
/// declared here so it merges into the app manifest.
/// </summary>
/// <remarks>
/// Declared without a <c>foregroundServiceType</c>, because the type is the app's (connectedDevice for a BLE sensor,
/// location for a run, dataSync for an upload...) and a declared type is a Google Play declaration for every app using
/// the package. Declare it in the app's AndroidManifest.xml with its FOREGROUND_SERVICE_* permission:
/// <code>&lt;service android:name="com.shiny.liveactivities.LiveActivityForegroundService" android:exported="false" android:foregroundServiceType="connectedDevice" /&gt;</code>
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
[Android.App.Service(
    Name = JavaName,
    Enabled = true,
    Exported = false
)]
public class LiveActivityForegroundService : Service
{
    /// <summary>The service's name in the manifest - the <c>android:name</c> to declare the type on.</summary>
    public const string JavaName = "com.shiny.liveactivities.LiveActivityForegroundService";

    static LiveActivityManager? owner;


    // set before the service is started, so the started service can find the manager without waiting for the host
    internal static void SetOwner(LiveActivityManager manager) => Volatile.Write(ref owner, manager);


    /// <inheritdoc />
    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        var manager = Volatile.Read(ref owner);
        if (manager == null)
            this.StopSelf();
        else
            manager.OnServiceStarted(this);

        // the activities and the work they stand for die with the process - nothing to come back for
        return StartCommandResult.NotSticky;
    }


    internal void Hold(int notificationId, Notification notification, ForegroundService serviceType)
        => ServiceCompat.StartForeground(this, notificationId, notification, (int)serviceType);


    // detach: the notification stays on screen as an ordinary (dismissible) one and is no longer the service's
    internal void Release(bool removeNotification)
        => ServiceCompat.StopForeground(this, removeNotification ? ServiceCompat.StopForegroundRemove : ServiceCompat.StopForegroundDetach);


    /// <summary>
    /// Android 15 stops dataSync and mediaProcessing foreground services after their daily limit (6 hours) - the
    /// service must leave the foreground right away or the app crashes
    /// </summary>
    public override void OnTimeout(int startId, ForegroundService fgsType)
        => Volatile.Read(ref owner)?.OnServiceTimedOut(this, (int)fgsType);


    /// <summary>Android 14 times a shortService foreground service out after about 3 minutes.</summary>
    public override void OnTimeout(int startId)
        => Volatile.Read(ref owner)?.OnServiceTimedOut(this, 0x800);


    /// <inheritdoc />
    public override void OnDestroy()
    {
        Volatile.Read(ref owner)?.OnServiceDestroyed(this);
        base.OnDestroy();
    }


    /// <inheritdoc />
    public override Android.OS.IBinder? OnBind(Intent? intent) => null;
}
