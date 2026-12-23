using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shiny.Locations;
#if !APPLE && !ANDROID
using Shiny.Locations.Infrastructure;
#endif

namespace Shiny;


public static class VisitServiceCollectionExtensions
{
    // ⚠️ Same signatures on every target (see GpsServiceCollectionExtensions) - a shared project compiled
    // against net11.0 must find the same methods in the platform assembly the app loads.

    /// <summary>
    /// Registers visit monitoring (<see cref="IVisitManager"/>) with default <see cref="VisitOptions"/> and the
    /// delegate that receives arrivals and departures. On platforms without visit monitoring the manager reports
    /// <see cref="AccessState.NotSupported"/>.
    /// </summary>
    public static IServiceCollection AddVisits<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.Interfaces)] TDelegate>(this IServiceCollection services) where TDelegate : class, IVisitDelegate
        => services.AddVisits<TDelegate>(new VisitOptions());


    /// <summary>
    /// Registers visit monitoring (<see cref="IVisitManager"/>) and the delegate that receives arrivals and
    /// departures. <paramref name="options"/> tunes Shiny's own detector on Android and is ignored on Apple
    /// platforms, which use the OS visit service.
    /// </summary>
    public static IServiceCollection AddVisits<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.Interfaces)] TDelegate>(this IServiceCollection services, VisitOptions options) where TDelegate : class, IVisitDelegate
    {
        services.AddSingletonAsImplementedInterfaces<TDelegate>();
        services.TryAddSingleton(options);

        if (!services.HasService<IVisitManager>())
        {
#if APPLE || ANDROID
            services.AddSingletonAsImplementedInterfaces<VisitManager>();
#else
            services.AddSingleton<IVisitManager, UnsupportedVisitManager>();
#endif
        }
        return services;
    }
}
