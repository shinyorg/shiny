using System.Threading.Tasks;
using Android.App;
using Android.Content;

// scheduled notifications live in AlarmManager, which forgets every alarm on reboot - BOOT_COMPLETED sets them again
[assembly: UsesPermission(Android.Manifest.Permission.ReceiveBootCompleted)]

namespace Shiny.Notifications;


[BroadcastReceiver(
    Name = ReceiverName,
    Enabled = true,
    Exported = false
)]
[IntentFilter([Intent.ActionBootCompleted])]
[IntentFilter([ExactAlarmPermissionChangedAction])]
[IntentFilter([AppBlockStateChangedAction, ChannelBlockStateChangedAction])]
public class ShinyNotificationBroadcastReceiver : ShinyBroadcastReceiver
{
    public const string ReceiverName = "com.shiny.notifications." + nameof(ShinyNotificationBroadcastReceiver);
    public const string EntryIntentAction = ReceiverName + ".ENTRY_ACTION";
    public const string AlarmIntentAction = ReceiverName + ".ALARM_ACTION";
    public const string DismissIntentAction = ReceiverName + ".DISMISS_ACTION";

    // AlarmManager.ActionScheduleExactAlarmPermissionStateChanged (API 31) - sent when exact alarm access is granted,
    // so the inexact alarms set without it are set again as exact ones
    public const string ExactAlarmPermissionChangedAction = "android.app.action.SCHEDULE_EXACT_ALARM_PERMISSION_STATE_CHANGED";

    // NotificationManager.ActionAppBlockStateChanged / ActionNotificationChannelBlockStateChanged (API 28) - sent only
    // to the app whose notifications (or one of whose channels) the user blocked or unblocked
    public const string AppBlockStateChangedAction = "android.app.action.APP_BLOCK_STATE_CHANGED";
    public const string ChannelBlockStateChangedAction = "android.app.action.NOTIFICATION_CHANNEL_BLOCK_STATE_CHANGED";


    protected override async Task OnReceiveAsync(Context? context, Intent? intent)
    {
        switch (intent?.Action)
        {
            case Intent.ActionBootCompleted:
            case ExactAlarmPermissionChangedAction:
                await this.Resolve<AndroidNotificationProcessor>().ProcessPending();
                break;

            case AlarmIntentAction:
                await this.Resolve<AndroidNotificationProcessor>().ProcessAlarm(intent);
                break;

            case EntryIntentAction:
                await this.Resolve<AndroidNotificationProcessor>().TryProcessIntent(intent);
                break;

            case DismissIntentAction:
                await this.Resolve<AndroidNotificationProcessor>().ProcessDismiss(intent);
                break;

            case AppBlockStateChangedAction:
            case ChannelBlockStateChangedAction:
                await this.Resolve<AndroidNotificationProcessor>().CheckAccessChanged();
                break;
        }
    }
}
