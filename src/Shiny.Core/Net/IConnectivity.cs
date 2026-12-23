using System;

namespace Shiny.Net;


/// <summary>
/// Monitors network connectivity state and changes
/// </summary>
public interface IConnectivity
{
    /// <summary>
    /// Fires when connectivity state changes
    /// </summary>
    event EventHandler? Changed;

    /// <summary>
    /// Gets the current connection types (WiFi, Cellular, etc.)
    /// </summary>
    ConnectionTypes ConnectionTypes { get; }

    /// <summary>
    /// Gets the current network access level
    /// </summary>
    NetworkAccess Access { get; }

    /// <summary>
    /// Gets whether the current connection costs the user money or data allowance - cellular, a personal hotspot,
    /// a Wi-Fi network the user marked metered, or (in the browser) Data Saver.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Android: the active network lacks <c>NET_CAPABILITY_NOT_METERED</c> (and, on API 30+,
    /// <c>NET_CAPABILITY_TEMPORARILY_NOT_METERED</c>). Apple: <c>NWPath.isExpensive</c>. Windows: the internet
    /// profile's <c>ConnectionCost</c> is fixed or variable, roaming, or at / over its data limit. Blazor WebAssembly:
    /// <c>navigator.connection.saveData</c> or a cellular connection type. Linux: a cellular (WWAN) interface is up.
    /// </para>
    /// <para>
    /// Metered is separate from <see cref="NetworkAccess.ConstrainedInternet"/> (Low Data Mode, roaming): a network
    /// can be either, both or neither. It is false when there is no connection.
    /// </para>
    /// <para>
    /// The default implementation, for an <see cref="IConnectivity"/> written before this property existed, treats
    /// any cellular connection as metered.
    /// </para>
    /// </remarks>
    bool IsMetered => this.ConnectionTypes.HasFlag(ConnectionTypes.Cellular);
}
