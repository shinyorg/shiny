using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;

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
    protected override void OnStart(Intent? intent) => isStarted = true;
    protected override void OnStop() => isStarted = false;

    public override IBinder? OnBind(Intent? intent) => null;
}
