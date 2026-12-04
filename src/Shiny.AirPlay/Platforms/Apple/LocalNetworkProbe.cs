using CoreFoundation;
using Microsoft.Extensions.Logging;
using Network;

namespace Shiny.AirPlay;


/// <summary>
/// Triggers the iOS / Mac Catalyst local network prompt by browsing for AirPlay devices for a moment.
/// </summary>
/// <remarks>
/// There is no API that reads the local network grant. A browse that finds a device proves access; a browse that
/// Network.framework rejects with <c>kDNSServiceErr_PolicyDenied</c> proves the user said no; anything else
/// (the prompt still up, or simply nothing on the network) is <see cref="AccessState.Unknown"/>.
/// </remarks>
internal static class LocalNetworkProbe
{
    const string ServiceType = "_airplay._tcp";
    const int PolicyDenied = -65570; // kDNSServiceErr_PolicyDenied
    const int StateWaiting = 4;      // nw_browser_state_waiting - not in the bound NWBrowserState enum
    static readonly TimeSpan Duration = TimeSpan.FromSeconds(1);


    public static async Task<AccessState> Run(ILogger logger, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<AccessState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var queue = new DispatchQueue("shiny.airplay.localnetwork");
        var browser = new NWBrowser(NWBrowserDescriptor.CreateBonjourService(ServiceType, "local."), new NWParameters());

        try
        {
            browser.SetDispatchQueue(queue);
            browser.IndividualChangesDelegate = (_, newResult) =>
            {
                if (newResult != null)
                    tcs.TrySetResult(AccessState.Available);
            };
            browser.SetStateChangesHandler((state, error) =>
            {
                var failed = state == NWBrowserState.Failed || (int)state == StateWaiting;
                if (failed && error is { ErrorDomain: NWErrorDomain.Dns, ErrorCode: PolicyDenied })
                    tcs.TrySetResult(AccessState.Denied);
            });
            browser.Start();

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(Duration);
            using var registration = timeout.Token.Register(() => tcs.TrySetResult(AccessState.Unknown));

            var result = await tcs.Task.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            logger.LocalNetworkProbe(ServiceType, result == AccessState.Available, result);
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LocalNetworkProbeFailed(ex);
            return AccessState.Unknown;
        }
        finally
        {
            browser.Cancel();
            browser.Dispose();
        }
    }
}
