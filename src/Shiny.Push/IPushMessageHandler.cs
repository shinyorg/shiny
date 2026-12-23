using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Shiny.Push;


/// <summary>
/// A module-level hook that sees every incoming data push before <see cref="IPushDelegate.OnReceived"/> and can claim
/// it. Register implementations in DI (every registered handler is asked, in registration order, until one claims).
/// Used by Shiny.Locations.Push for location queries; any module that rides on push messages (e.g. call signalling)
/// can use it to keep its messages away from the app's push delegate.
/// </summary>
/// <remarks>
/// Where it runs: Android FCM messages that reach the app (data messages, and notification messages while in the
/// foreground); background/silent remote notifications on iOS, Mac Catalyst, tvOS and macOS; raw notifications on Windows.
/// On Android the FCM service waits for this task (up to <see cref="AndroidHandlerBudget"/>) before it lets the process
/// go, so await the work rather than firing and forgetting it. Return false quickly for messages that aren't yours.
/// </remarks>
public interface IPushMessageHandler
{
    /// <summary>How long Android's FCM service waits on the handlers for one message - FCM gives a high-priority message about 20 seconds.</summary>
    public static TimeSpan AndroidHandlerBudget { get; } = TimeSpan.FromSeconds(19);

    /// <summary>
    /// Return true when this handler consumed the push: <see cref="IPushDelegate.OnReceived"/> is then not called for it.
    /// </summary>
    Task<bool> TryHandle(PushNotification push);
}


static class PushMessageHandling
{
    /// <summary>Asks each <see cref="IPushMessageHandler"/> in turn; true once one claims the push. A throwing handler counts as not claiming.</summary>
    public static async Task<bool> TryClaim(this IServiceProvider services, PushNotification push, ILogger logger)
    {
        var handlers = services.GetServices<IPushMessageHandler>().ToList();
        foreach (var handler in handlers)
        {
            try
            {
                if (await handler.TryHandle(push).ConfigureAwait(false))
                {
                    logger.LogDebug("Push claimed by {Handler}", handler.GetType().FullName);
                    return true;
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "IPushMessageHandler {Handler} failed", handler.GetType().FullName);
            }
        }
        return false;
    }
}
