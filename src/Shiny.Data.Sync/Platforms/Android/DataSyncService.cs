using System.Threading;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Microsoft.Extensions.Logging;
using Shiny.Data.Sync.Infrastructure;

namespace Shiny.Data.Sync;


[Android.App.Service(
    Enabled = true,
    Exported = false,
    ForegroundServiceType = ForegroundService.TypeDataSync
)]
public class DataSyncService : ShinyAndroidForegroundService<IDataSyncManager, IDataSyncDelegate>
{
    public static bool IsStarted { get; private set; }
    static DataSyncService? current;

    protected override ForegroundService StartForegroundServiceType => ForegroundService.TypeDataSync;

    CancellationTokenSource? loopCancel;


    protected override void OnStart(Intent? intent)
    {
        current = this;
        if (!IsStarted)
        {
            IsStarted = true;
            this.loopCancel = new CancellationTokenSource();
            this.RunLoop(this.loopCancel.Token);
        }
    }


    void RunLoop(CancellationToken cancelToken) => this.GetService<HttpClientDataSyncProcess>().Run(() =>
    {
        // this service was stopped (timeout, task removed) - the loop ended because of it, and a newer
        // service instance may already be running its own loop
        if (cancelToken.IsCancellationRequested)
            return;

        // the loop only exits once the outbox is empty - an op queued while it was shutting down saw
        // IsStarted == true and didn't start the service, so run the loop again instead of stopping
        var queued = this.GetService<Shiny.Extensions.Stores.Repositories.IRepository>().GetAll<SyncOperation>().Count;
        if (queued > 0)
            this.RunLoop(cancelToken);
        else
            this.Stop();
    }, cancelToken);


    protected override void OnStop()
    {
        // stop the outbox loop with the service - left running, it raced the loop of the next service start
        // and both sent the same pending operation
        this.loopCancel?.Cancel();
        this.loopCancel?.Dispose();
        this.loopCancel = null;

        if (current == this || current == null)
        {
            IsStarted = false;
            current = null;
        }
    }


    /// <summary>
    /// The OS says this service's time is up: Android 15 caps dataSync foreground services at a 6-hour daily budget
    /// and delivers onTimeout - NOT stopping promptly crashes the app ("A foreground service of type dataSync did not
    /// stop within its timeout"). Queued operations stay in the outbox; the manager re-arms the service on the next
    /// Queue() or app start, so a timeout defers work instead of losing it.
    /// </summary>
    public override void OnTimeout(int startId)
    {
        this.Logger.LogWarning(
            "DataSyncService hit its foreground-service time limit - stopping; queued operations resume on the next service start");
        this.Stop();
    }


    /// <inheritdoc cref="OnTimeout(int)"/>
    public override void OnTimeout(int startId, ForegroundService fgsType)
        => this.OnTimeout(startId);


    public override IBinder? OnBind(Intent? intent) => null;
}
