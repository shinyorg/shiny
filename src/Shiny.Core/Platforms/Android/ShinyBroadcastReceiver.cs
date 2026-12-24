using System;
using System.Threading.Tasks;
using Android.Content;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shiny.Hosting;

namespace Shiny;


public abstract class ShinyBroadcastReceiver : BroadcastReceiver
{
    protected T Resolve<T>() => Host.Current.Services.GetRequiredService<T>()!;
    protected virtual void LogError<T>(Exception exception, string message)
        => Host.Current.Logging.CreateLogger<T>().LogError(exception, message);


    protected abstract Task OnReceiveAsync(Context? context, Intent? intent);
    public override void OnReceive(Context? context, Intent? intent)
    {
        var pendingResult = this.GoAsync();
        _ = this.Run(context, intent, pendingResult);
    }


    async Task Run(Context? context, Intent? intent, PendingResult? pendingResult)
    {
        // Finish must always run - a receiver that never finishes holds the broadcast until the OS kills the process.
        // OnReceiveAsync can also throw synchronously (a non-async override), which never reached a ContinueWith
        try
        {
            await this.OnReceiveAsync(context, intent).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try
            {
                this.LogError<ShinyBroadcastReceiver>(ex, "Error in broadcast receiver");
            }
            catch
            {
                // logging must not stop Finish
            }
        }
        finally
        {
            pendingResult?.Finish();
        }
    }
}
