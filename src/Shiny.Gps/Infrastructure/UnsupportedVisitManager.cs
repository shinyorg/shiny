#if !APPLE && !ANDROID
using System;
using System.Threading.Tasks;

namespace Shiny.Locations.Infrastructure;


/// <summary>
/// The <see cref="IVisitManager"/> registered where there is no visit monitoring (Windows, Linux, the browser,
/// plain .NET).
/// </summary>
internal sealed class UnsupportedVisitManager : IVisitManager
{
    public bool IsStarted => false;
    public Task<AccessState> RequestAccess() => Task.FromResult(AccessState.NotSupported);
    public Task Start() => throw new PlatformNotSupportedException("Visit monitoring is only available on iOS, Mac Catalyst, macOS and Android");
    public Task Stop() => Task.CompletedTask;
}
#endif
