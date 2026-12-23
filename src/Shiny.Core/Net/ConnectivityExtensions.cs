using Shiny.Net;

namespace Shiny;


public static class ConnectivityExtensions
{
    /// <summary>
    /// Returns true when the internet is reachable. <see cref="NetworkAccess.ConstrainedInternet"/> (roaming, Low
    /// Data Mode, a captive portal) counts unless <paramref name="allowConstrained"/> is false.
    /// </summary>
    public static bool IsInternetAvailable(this IConnectivity connectivity, bool allowConstrained = true)
        => connectivity.Access == NetworkAccess.Internet || (allowConstrained && connectivity.Access == NetworkAccess.ConstrainedInternet);


    /// <summary>
    /// Returns true when the current connection meets <paramref name="access"/>: <see cref="InternetAccess.None"/>
    /// always does, <see cref="InternetAccess.Any"/> needs any internet, and <see cref="InternetAccess.Unmetered"/>
    /// needs internet that is neither constrained nor <see cref="IConnectivity.IsMetered"/>.
    /// </summary>
    public static bool IsInternetAvailable(this IConnectivity connectivity, InternetAccess access) => access switch
    {
        InternetAccess.None => true,
        InternetAccess.Any => connectivity.IsInternetAvailable(true),
        InternetAccess.Unmetered => connectivity.IsUnmeteredInternetAvailable(),
        _ => false
    };


    /// <summary>
    /// Returns true when the internet is reachable over a connection that is neither metered
    /// (<see cref="IConnectivity.IsMetered"/>) nor constrained (roaming / Low Data Mode) - the connection to save
    /// large transfers and optional syncs for.
    /// </summary>
    public static bool IsUnmeteredInternetAvailable(this IConnectivity connectivity)
        => connectivity.IsInternetAvailable(false) && !connectivity.IsMetered;
}
