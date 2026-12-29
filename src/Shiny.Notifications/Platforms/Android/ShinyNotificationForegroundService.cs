using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Content.PM;
using AndroidX.Core.App;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shiny.Hosting;

// the base permission every foreground service needs - the type-specific FOREGROUND_SERVICE_* one is the app's to declare
[assembly: UsesPermission(Android.Manifest.Permission.ForegroundService)]

namespace Shiny.Notifications;


/// <summary>
/// The foreground service behind <c>INotificationManager.StartForeground</c> - it does no work itself, it only holds
/// the app in the foreground with a Shiny notification as its notification until <c>StopForeground</c>.
/// </summary>
/// <remarks>
/// Declared without a <c>foregroundServiceType</c>, so it adds no Google Play foreground-service declaration to every
/// app using notifications. On Android 10+ the type passed to StartForeground must be in the manifest: declare it
/// with the matching FOREGROUND_SERVICE_* permission in the app's AndroidManifest.xml, e.g.
/// <code>&lt;service android:name="com.shiny.notifications.ShinyNotificationForegroundService" android:exported="false" android:foregroundServiceType="dataSync" /&gt;</code>
/// Note that Android 15 limits dataSync (and mediaProcessing) foreground services to 6 hours a day - when the limit is
/// reached Android times the service out and Shiny stops it (its notification is removed).
/// </remarks>
[Android.App.Service(
    Name = "com.shiny.notifications.ShinyNotificationForegroundService",
    Enabled = true,
    Exported = false
)]
public class ShinyNotificationForegroundService : ShinyAndroidForegroundService
{
    const string ExtraNotificationId = "ShinyForegroundNotificationId";
    const string ExtraServiceType = "ShinyForegroundServiceType";
    const string ExtraNotificationJson = "ShinyForegroundNotification";
    const string ExtraRemoveNotification = "ShinyForegroundRemoveNotification";

    static readonly object sync = new();
    static Android.App.Notification? pendingNative;
    static TaskCompletionSource? starting;

    /// <summary>
    /// The id of the notification the service is showing, while it runs
    /// </summary>
    public static int? CurrentNotificationId { get; private set; }

    /// <summary>
    /// True while the service runs in the foreground
    /// </summary>
    public static bool IsStarted => CurrentNotificationId != null;


    /// <summary>
    /// Starts the service with <paramref name="native"/> as its notification and waits until Android has it in the
    /// foreground. Throws InvalidOperationException with Android's reason when it refuses.
    /// </summary>
    internal static async Task Start(AndroidPlatform platform, int notificationId, string notificationJson, Android.App.Notification native, ForegroundService serviceType)
    {
        // a service that is started but can't reach the foreground crashes the process
        // (ForegroundServiceDidNotStartInTimeException), so everything Android checks is checked first
        AssertCanStart(platform, serviceType);

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (sync)
        {
            pendingNative = native;
            starting = tcs;
        }

        var intent = new Intent(platform.AppContext, typeof(ShinyNotificationForegroundService));
        intent.SetAction(AndroidPlatform.ActionServiceStart);
        intent.PutExtra(ExtraNotificationId, notificationId);
        intent.PutExtra(ExtraServiceType, (int)serviceType);
        intent.PutExtra(ExtraNotificationJson, notificationJson);

        try
        {
            // Android 12+ refuses a foreground service start from the background (ForegroundServiceStartNotAllowedException)
            platform.AppContext.StartForegroundService(intent);
        }
        catch (Java.Lang.Exception ex)
        {
            lock (sync)
            {
                pendingNative = null;
                starting = null;
            }
            throw new InvalidOperationException("Android refused to start the foreground service: " + ex.Message, ex);
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await tcs.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw new InvalidOperationException("The notification foreground service did not start");
        }
    }


    // foregroundServiceType bits and the permission Android 14+ requires for each (shortService needs none)
    static readonly (int Bit, string Name, string? Permission)[] serviceTypes =
    [
        (0x1, "dataSync", "android.permission.FOREGROUND_SERVICE_DATA_SYNC"),
        (0x2, "mediaPlayback", "android.permission.FOREGROUND_SERVICE_MEDIA_PLAYBACK"),
        (0x4, "phoneCall", "android.permission.FOREGROUND_SERVICE_PHONE_CALL"),
        (0x8, "location", "android.permission.FOREGROUND_SERVICE_LOCATION"),
        (0x10, "connectedDevice", "android.permission.FOREGROUND_SERVICE_CONNECTED_DEVICE"),
        (0x20, "mediaProjection", "android.permission.FOREGROUND_SERVICE_MEDIA_PROJECTION"),
        (0x40, "camera", "android.permission.FOREGROUND_SERVICE_CAMERA"),
        (0x80, "microphone", "android.permission.FOREGROUND_SERVICE_MICROPHONE"),
        (0x100, "health", "android.permission.FOREGROUND_SERVICE_HEALTH"),
        (0x200, "remoteMessaging", "android.permission.FOREGROUND_SERVICE_REMOTE_MESSAGING"),
        (0x400, "systemExempted", "android.permission.FOREGROUND_SERVICE_SYSTEM_EXEMPTED"),
        (0x800, "shortService", null),
        (0x2000, "mediaProcessing", "android.permission.FOREGROUND_SERVICE_MEDIA_PROCESSING"),
        (0x40000000, "specialUse", "android.permission.FOREGROUND_SERVICE_SPECIAL_USE")
    ];


    /// <summary>
    /// Throws InvalidOperationException when Android would refuse to put the service in the foreground with
    /// <paramref name="serviceType"/> - a missing permission or a type the manifest doesn't declare for the service
    /// </summary>
    static void AssertCanStart(AndroidPlatform platform, ForegroundService serviceType)
    {
        if (!platform.IsInManifest("android.permission.FOREGROUND_SERVICE"))
            throw new InvalidOperationException("StartForeground needs the FOREGROUND_SERVICE permission in the app manifest");

        // below Android 10 a foreground service has no type
        if (!OperatingSystem.IsAndroidVersionAtLeast(29))
            return;

        var requested = (int)serviceType;
        if (requested == 0 && OperatingSystem.IsAndroidVersionAtLeast(34))
            throw new InvalidOperationException("Android 14+ requires a foreground service type - pass the type declared for com.shiny.notifications.ShinyNotificationForegroundService in the app manifest");

        var declared = GetDeclaredServiceType(platform);
        if ((declared & requested) != requested)
        {
            throw new InvalidOperationException(
                $"Foreground service type {serviceType} is not declared for com.shiny.notifications.ShinyNotificationForegroundService in the app manifest " +
                $"(android:foregroundServiceType) - Android refuses to start it"
            );
        }

        if (!OperatingSystem.IsAndroidVersionAtLeast(34))
            return;

        var missing = serviceTypes
            .Where(x => (requested & x.Bit) != 0 && x.Permission != null && !platform.IsInManifest(x.Permission))
            .Select(x => x.Permission!)
            .ToList();

        if (missing.Count > 0)
            throw new InvalidOperationException($"Foreground service type {serviceType} needs {String.Join(", ", missing)} in the app manifest on Android 14+");
    }


    static int GetDeclaredServiceType(AndroidPlatform platform)
    {
        var context = platform.AppContext;
        var component = new ComponentName(context.PackageName!, "com.shiny.notifications.ShinyNotificationForegroundService");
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


    /// <summary>
    /// Takes the service out of the foreground and stops it - <paramref name="removeNotification"/> false leaves the
    /// notification showing as an ordinary one
    /// </summary>
    internal static void Stop(AndroidPlatform platform, bool removeNotification)
    {
        if (!IsStarted)
            return;

        var intent = new Intent(platform.AppContext, typeof(ShinyNotificationForegroundService));
        intent.SetAction(AndroidPlatform.ActionServiceStop);
        intent.PutExtra(ExtraRemoveNotification, removeNotification);
        platform.AppContext.StartService(intent);
    }


    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (intent?.Action == AndroidPlatform.ActionServiceStop)
        {
            var remove = intent.GetBooleanExtra(ExtraRemoveNotification, true);
            ServiceCompat.StopForeground(this, remove ? ServiceCompat.StopForegroundRemove : ServiceCompat.StopForegroundDetach);
            CurrentNotificationId = null;
            this.StopSelf();
            return StartCommandResult.NotSticky;
        }

        TaskCompletionSource? tcs;
        Android.App.Notification? native;
        lock (sync)
        {
            tcs = starting;
            native = pendingNative;
            starting = null;
            pendingNative = null;
        }

        try
        {
            var id = intent?.GetIntExtra(ExtraNotificationId, 0) ?? 0;
            var type = intent?.GetIntExtra(ExtraServiceType, 0) ?? 0;
            // the process was recreated: the built notification is gone, rebuild it from the stored one
            native ??= Rebuild(intent?.GetStringExtra(ExtraNotificationJson));

            if (id == 0 || native == null)
                throw new InvalidOperationException("The foreground service was started without a notification");

            native.Flags |= NotificationFlags.ForegroundService;
            ServiceCompat.StartForeground(this, id, native, type);
            CurrentNotificationId = id;
            tcs?.TrySetResult();
        }
        catch (System.Exception ex)
        {
            // e.g. Android 14's MissingForegroundServiceTypeException - the caller gets Android's reason
            try { this.Logger.LogError(ex, "Notification foreground service could not start"); } catch { }
            tcs?.TrySetException(new InvalidOperationException("Android refused to start the foreground service: " + ex.Message, ex));
            CurrentNotificationId = null;
            this.StopSelf();
        }
        // the app's work died with its process - nothing to come back for
        return StartCommandResult.NotSticky;
    }


    static Android.App.Notification? Rebuild(string? json)
    {
        if (json.IsEmpty() || !Host.IsInitialized)
            return null;

        var serializer = Host.ServiceProvider.GetRequiredService<ISerializer>();
        var manager = Host.ServiceProvider.GetRequiredService<AndroidNotificationManager>();
        var notification = serializer.Deserialize<AndroidNotification>(json!);
        if (notification == null)
            return null;

        var channel = manager.ResolveChannel(notification);
        return manager.CreateNativeBuilder(notification, channel).SetOngoing(true)!.Build();
    }


    /// <summary>
    /// Android 15 stops dataSync and mediaProcessing foreground services after their daily limit (6 hours) - the
    /// service must leave the foreground right away or the app crashes
    /// </summary>
    public override void OnTimeout(int startId, ForegroundService fgsType) => this.StopOnTimeout((int)fgsType);


    /// <summary>
    /// Android 14 times a shortService foreground service out after about 3 minutes
    /// </summary>
    public override void OnTimeout(int startId) => this.StopOnTimeout(0x800);


    void StopOnTimeout(int fgsType)
    {
        try { this.Logger.LogWarning("Notification foreground service timed out (type {Type}) - Android's time limit for it was reached; stopping", fgsType); } catch { }
        ServiceCompat.StopForeground(this, ServiceCompat.StopForegroundRemove);
        CurrentNotificationId = null;
        this.StopSelf();
    }


    public override void OnDestroy()
    {
        CurrentNotificationId = null;
        base.OnDestroy();
    }


    protected override void OnStart(Intent? intent) { }
    protected override void OnStop() { }
}
