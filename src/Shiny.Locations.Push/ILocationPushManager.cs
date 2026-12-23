using System.Collections.Generic;
using System.Threading.Tasks;

namespace Shiny.Locations;


/// <summary>
/// Location query push: your server sends a push asking "where is this device?", and the device answers by POSTing
/// its location to the reply URL in the push - with no UI. See <see cref="LocationPushRegistration"/> for what to send
/// your server.
/// </summary>
public interface ILocationPushManager
{
    /// <summary>
    /// Asks for the location permission queries need: Always on iOS; fine/coarse plus ACCESS_BACKGROUND_LOCATION on
    /// Android. Without it every query is answered <c>denied</c>.
    /// </summary>
    Task<AccessState> RequestAccess();

    /// <summary>
    /// Starts receiving location queries and returns the token for your server. iOS: writes the configuration to the
    /// app group and calls <c>startMonitoringLocationPushes</c> (needs the <c>com.apple.developer.location.push</c>
    /// entitlement, granted by Apple on request). Android: registers Shiny.Push if it is not registered yet.
    /// </summary>
    /// <exception cref="System.PlatformNotSupportedException">The platform has no location push (Blazor WebAssembly, desktop).</exception>
    Task<LocationPushRegistration> Register();

    /// <summary>Stops answering queries; any that still arrive are answered <c>denied</c>.</summary>
    Task Unregister();

    /// <summary>The current registration, or null when not registered.</summary>
    LocationPushRegistration? CurrentRegistration { get; }

    /// <summary>
    /// The most recent answered queries, newest first. On iOS the extension writes them to the app group and they are
    /// collected here (and raised through <see cref="ILocationPushDelegate.OnReplied"/>) when the app runs.
    /// </summary>
    IReadOnlyList<LocationQueryRecord> GetRecentQueries();

    /// <summary>
    /// Replaces the static headers sent with every reply (null or empty removes them). Prefer a signed reply URL in
    /// the push: on iOS these are stored in the app group container where the extension can read them.
    /// </summary>
    Task UpdateReplyHeaders(IReadOnlyDictionary<string, string>? headers);
}
