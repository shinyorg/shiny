using System;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Gms.Location;

// Play services drops every geofence on reboot and when the app is updated - either broadcast starts the process,
// and GeofenceManager's startup task registers them again
[assembly: UsesPermission(Android.Manifest.Permission.ReceiveBootCompleted)]

namespace Shiny.Locations;


[BroadcastReceiver(
    Name = GeofenceManager.ReceiverName,
    Enabled = true,
    Exported = false
)]
[IntentFilter([Intent.ActionBootCompleted, Intent.ActionMyPackageReplaced])]
public class GeofenceBroadcastReceiver : ShinyBroadcastReceiver
{
    public static Func<GeofencingEvent, Task>? Process { get; set; }

    protected override async Task OnReceiveAsync(Context? context, Intent? intent)
    {
        // boot / package replaced need nothing here: the host (and the startup task that re-registers) is already up
        if (intent?.Action == GeofenceManager.IntentAction && Process != null)
        {
            var e = GeofencingEvent.FromIntent(intent);
            if (e != null)
                await Process(e);
        }
    }
}
