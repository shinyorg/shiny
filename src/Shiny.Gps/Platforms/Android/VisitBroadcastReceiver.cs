using System;
using System.Threading.Tasks;
using Android.App;
using Android.Content;

// location requests made with a PendingIntent are dropped on reboot and when the app is updated - either
// broadcast starts the process, and VisitManager's startup task requests them again
[assembly: UsesPermission(Android.Manifest.Permission.ReceiveBootCompleted)]

namespace Shiny.Locations;


[BroadcastReceiver(
    Name = VisitManager.ReceiverName,
    Enabled = true,
    Exported = false
)]
[IntentFilter([Intent.ActionBootCompleted, Intent.ActionMyPackageReplaced])]
public class VisitBroadcastReceiver : ShinyBroadcastReceiver
{
    public static Func<Intent, Task>? Process { get; set; }

    protected override async Task OnReceiveAsync(Context? context, Intent? intent)
    {
        // boot / package replaced need nothing here: the host (and the startup task) is already up
        if (intent?.Action == VisitManager.IntentAction && Process != null)
            await Process(intent).ConfigureAwait(false);
    }
}
