using Android.App;
using Android.Content.PM;

namespace Shiny.LiveActivities;


/// <summary>
/// The Android-only live activity members on the injected <see cref="ILiveActivityManager"/>, so Android code doesn't
/// have to cast to <see cref="LiveActivityManager"/>. When the registered manager isn't Shiny's Android one they do
/// nothing: null / false.
/// </summary>
public static class AndroidLiveActivityExtensions
{
    /// <summary>The id of the Android notification the activity is posted as - see <see cref="LiveActivityManager.GetNotificationId"/>.</summary>
    public static int? GetNotificationId(this ILiveActivityManager manager, string activityId)
        => (manager as LiveActivityManager)?.GetNotificationId(activityId);


    /// <summary>The notification currently posted for the activity - see <see cref="LiveActivityManager.GetNotification(string)"/>.</summary>
    public static Notification? GetNotification(this ILiveActivityManager manager, string activityId)
        => (manager as LiveActivityManager)?.GetNotification(activityId);


    /// <summary>
    /// Keeps the app process alive with a foreground service running on the activity's own notification - see
    /// <see cref="LiveActivityManager.StartForeground"/>.
    /// </summary>
    public static Task<bool> StartForeground(this ILiveActivityManager manager, string activityId, ForegroundService serviceType, CancellationToken cancelToken = default)
        => manager is LiveActivityManager android
            ? android.StartForeground(activityId, serviceType, cancelToken)
            : Task.FromResult(false);


    /// <summary>
    /// Takes the activity out of the foreground without ending it - see <see cref="LiveActivityManager.StopForeground"/>.
    /// </summary>
    public static void StopForeground(this ILiveActivityManager manager, string activityId)
        => (manager as LiveActivityManager)?.StopForeground(activityId);
}
