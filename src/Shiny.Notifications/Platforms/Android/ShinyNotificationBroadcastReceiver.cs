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
public class ShinyNotificationBroadcastReceiver : ShinyBroadcastReceiver
{
    public const string ReceiverName = "com.shiny.notifications." + nameof(ShinyNotificationBroadcastReceiver);
    public const string EntryIntentAction = ReceiverName + ".ENTRY_ACTION";
    public const string AlarmIntentAction = ReceiverName + ".ALARM_ACTION";

    // AlarmManager.ActionScheduleExactAlarmPermissionStateChanged (API 31) - sent when exact alarm access is granted,
    // so the inexact alarms set without it are set again as exact ones
    public const string ExactAlarmPermissionChangedAction = "android.app.action.SCHEDULE_EXACT_ALARM_PERMISSION_STATE_CHANGED";


    protected override async Task OnReceiveAsync(Context? context, Intent? intent)
    {
        switch (intent?.Action)
        {
            case Intent.ActionBootCompleted:
            case ExactAlarmPermissionChangedAction:
                this.Resolve<AndroidNotificationProcessor>().ProcessPending();
                break;

            case AlarmIntentAction:
                this.Resolve<AndroidNotificationProcessor>().ProcessAlarm(intent);
                break;

            case EntryIntentAction:
                await this.Resolve<AndroidNotificationProcessor>().TryProcessIntent(intent);
                //context?.SendBroadcast(new Intent(Intent.ActionCloseSystemDialogs));
                break;
        }
    }
}
