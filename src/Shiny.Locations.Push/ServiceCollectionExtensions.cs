using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Shiny.Locations;

namespace Shiny;


/// <summary>Registers location query push.</summary>
public static class LocationPushServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="ILocationPushManager"/> with a delegate. iOS also needs
    /// <c>&lt;ShinyLocationPushExtension&gt;true&lt;/ShinyLocationPushExtension&gt;</c> and
    /// <c>&lt;ShinyLocationPushAppGroup&gt;</c> in the app's project file, and Apple's
    /// <c>com.apple.developer.location.push</c> entitlement. If you also call AddGps / AddPush yourself, call them first -
    /// this only adds the GPS (permission) and push (Android FCM) services when they are not registered yet.
    /// </summary>
    public static IServiceCollection AddLocationPush<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.Interfaces)] TDelegate>(this IServiceCollection services, LocationPushConfig? config = null)
        where TDelegate : class, ILocationPushDelegate
    {
        services.AddSingletonAsImplementedInterfaces<TDelegate>();
        return services.AddLocationPush(config);
    }


    /// <summary>Registers <see cref="ILocationPushManager"/> without a delegate - see <see cref="AddLocationPush{TDelegate}"/>.</summary>
    public static IServiceCollection AddLocationPush(this IServiceCollection services, LocationPushConfig? config = null)
    {
        services.AddSingleton(config ?? new LocationPushConfig());

#if IOS
        if (!services.Any(x => x.ServiceType == typeof(IGpsManager)))
            services.AddGps();

        services.AddSingletonAsImplementedInterfaces<LocationPushManager>();
#elif ANDROID
        if (!services.Any(x => x.ServiceType == typeof(IGpsManager)))
            services.AddGps();

        if (!services.Any(x => x.ServiceType == typeof(Shiny.Push.IPushManager)))
            services.AddPush();

        services.AddSingletonAsImplementedInterfaces<LocationPushManager>();
#else
        services.AddSingleton<ILocationPushManager, UnsupportedLocationPushManager>();
#endif
        return services;
    }
}
