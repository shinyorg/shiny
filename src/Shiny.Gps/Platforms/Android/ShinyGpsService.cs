using System;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Microsoft.Extensions.Logging;

namespace Shiny.Locations;


[Android.App.Service(
    Enabled = true,
    Exported = true,
    ForegroundServiceType = ForegroundService.TypeLocation
)]
public class ShinyGpsService : ShinyAndroidForegroundService<IGpsManager, IGpsDelegate>
{
    static volatile bool isStarted;
    public static bool IsStarted => isStarted;
    protected override ForegroundService StartForegroundServiceType => ForegroundService.TypeLocation;


    protected override void OnStart(Intent? intent)
    {
        this.Service!.GpsReadingReceived += this.OnGpsReading;
        isStarted = true;
    }


    // readings of a batched LocationResult arrive back to back - chain them so the delegates see them in order
    readonly object readingSync = new();
    Task readingTail = Task.CompletedTask;

    void OnGpsReading(object? sender, GpsReading reading)
    {
        lock (this.readingSync)
            this.readingTail = this.RunDelegates(this.readingTail, reading);
    }


    async Task RunDelegates(Task previous, GpsReading reading)
    {
        await previous.ConfigureAwait(false);
        try
        {
            await this.Delegates!
                .RunDelegates(x => x.OnReading(reading), this.Logger)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            this.Logger.LogError(ex, "Error processing GPS reading");
        }
    }


    protected override void OnStop()
    {
        if (this.Service != null)
            this.Service.GpsReadingReceived -= this.OnGpsReading;

        isStarted = false;
    }

    public override IBinder? OnBind(Intent? intent) => null;
}
