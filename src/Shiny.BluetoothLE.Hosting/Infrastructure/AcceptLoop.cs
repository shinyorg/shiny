using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace Shiny.BluetoothLE.Hosting.Infrastructure;


/// <summary>
/// Runs a blocking L2CAP accept loop that survives a passing error but not a persistent one.
/// </summary>
/// <remarks>
/// The loops used to log and immediately accept again, so a listener that failed every time (the adapter switched
/// off, the socket gone bad) spun at 100% CPU for as long as the app lived. A failure now waits before the next
/// attempt, longer each time, and the loop gives up after <see cref="MaxConsecutiveFailures"/> in a row. Giving up
/// used to be silent, with the listener left open, so a holder of the PSM (L2CapTicketBroker) kept handing it out;
/// <see cref="Start"/> closes the listener and faults the task it returns, which is L2CapInstance.Completion.
/// </remarks>
static class AcceptLoop
{
    public const int MaxConsecutiveFailures = 5;
    public static readonly TimeSpan DefaultRetryDelay = TimeSpan.FromMilliseconds(500);


    /// <summary>
    /// Calls <paramref name="acceptNext"/> until it returns false (the listener closed), the token is cancelled, or it
    /// throws <see cref="MaxConsecutiveFailures"/> times in a row. A success resets the failure count.
    /// </summary>
    /// <param name="acceptNext">Accepts and dispatches one connection; false ends the loop.</param>
    /// <param name="onFailure">Told about each failure, with the consecutive count and whether the loop is giving up.</param>
    /// <param name="cancellationToken">Ends the loop; an exception thrown once it is cancelled is not a failure.</param>
    /// <param name="retryDelay">The wait after the first failure; the nth waits n times as long.</param>
    /// <returns>The last error when it gave up; null when it ended because the listener closed or it was cancelled.</returns>
    public static Exception? Run(
        Func<bool> acceptNext,
        Action<Exception, int, bool> onFailure,
        CancellationToken cancellationToken,
        TimeSpan? retryDelay = null
    )
    {
        var delay = retryDelay ?? DefaultRetryDelay;
        var failures = 0;
        var keepGoing = true;
        Exception? gaveUp = null;

        while (keepGoing && !cancellationToken.IsCancellationRequested)
        {
            try
            {
                keepGoing = acceptNext();
                failures = 0;
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                keepGoing = false;
            }
            catch (Exception ex)
            {
                failures++;
                var givingUp = failures >= MaxConsecutiveFailures;
                onFailure(ex, failures, givingUp);
                if (givingUp)
                    gaveUp = ex;

                // WaitOne returns true when the token is cancelled during the wait
                keepGoing = !givingUp && !cancellationToken.WaitHandle.WaitOne(delay * failures);
            }
        }
        return gaveUp;
    }


    /// <summary>
    /// Runs <see cref="Run"/> on the thread pool. The task completes when the loop ends normally; when it gives up,
    /// <paramref name="onGiveUp"/> (close the listener) runs first and the task faults with the last error.
    /// </summary>
    public static Task Start(
        Func<bool> acceptNext,
        Action<Exception, int, bool> onFailure,
        Action onGiveUp,
        CancellationToken cancellationToken,
        TimeSpan? retryDelay = null
    ) => Task.Run(() =>
    {
        var error = Run(acceptNext, onFailure, cancellationToken, retryDelay);
        if (error != null)
        {
            try
            {
                onGiveUp();
            }
            catch
            {
                // the listener is already broken - closing it is best effort
            }
            ExceptionDispatchInfo.Throw(error);
        }
    });
}
