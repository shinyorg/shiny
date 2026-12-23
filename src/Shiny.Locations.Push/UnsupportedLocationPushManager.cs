using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Shiny.Locations;


/// <summary>
/// Every target without location push: Blazor WebAssembly (a service worker has no Geolocation API, so a Web Push
/// wake-up cannot get a location), Windows, macOS, Mac Catalyst and plain .NET.
/// </summary>
public class UnsupportedLocationPushManager : ILocationPushManager
{
    /// <inheritdoc />
    public LocationPushRegistration? CurrentRegistration => null;

    /// <inheritdoc />
    public Task<AccessState> RequestAccess() => Task.FromResult(AccessState.NotSupported);

    /// <inheritdoc />
    public Task<LocationPushRegistration> Register() => throw new PlatformNotSupportedException(
        OperatingSystem.IsBrowser()
            ? "Location push is not possible in the browser: a service worker has no Geolocation API, so a Web Push wake-up cannot get a location."
            : "Location push is only supported on iOS and Android."
    );

    /// <inheritdoc />
    public Task Unregister() => Task.CompletedTask;

    /// <inheritdoc />
    public IReadOnlyList<LocationQueryRecord> GetRecentQueries() => [];

    /// <inheritdoc />
    public Task UpdateReplyHeaders(IReadOnlyDictionary<string, string>? headers) => Task.CompletedTask;
}
