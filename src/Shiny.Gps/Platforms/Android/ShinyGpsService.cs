using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Microsoft.Extensions.Logging;

namespace Shiny.Locations;


[Android.App.Service(
    Enabled = true,
    Exported = false,
    ForegroundServiceType = ForegroundService.TypeLocation
)]
public class ShinyGpsService : ShinyAndroidForegroundService<IGpsManager, IGpsDelegate>
{
    static volatile bool isStarted;
    public static bool IsStarted => isStarted;
    protected override ForegroundService StartForegroundServiceType => ForegroundService.TypeLocation;


    // the service only keeps the process in the foreground - AbstractGpsManager runs the delegates for every
    // reading whether or not the service is running, so a reading can't reach them twice during start/stop
    protected override void OnStart(Intent? intent)
    {
        // the OS re-creates the service after the process dies (RedeliverIntent), and a StopListener can land
        // before a just-requested start runs - without a Realtime listener to keep alive, don't stay up
        if (this.Service is AbstractGpsManager manager && !manager.IsRealtimeServiceWanted)
        {
            this.Logger.LogDebug("No Realtime GPS listener - stopping the GPS foreground service");
            this.Stop();
            return;
        }
        isStarted = true;
    }


    protected override void OnStop() => isStarted = false;


    public override void OnDestroy()
    {
        isStarted = false;
        base.OnDestroy();
    }

    public override IBinder? OnBind(Intent? intent) => null;
}
