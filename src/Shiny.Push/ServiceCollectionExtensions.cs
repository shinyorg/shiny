using System.Diagnostics.CodeAnalysis;
using Shiny.Push;
using Microsoft.Extensions.DependencyInjection;
using Shiny.Hosting;
#if ANDROID
using Microsoft.Extensions.DependencyInjection.Extensions;
#endif

namespace Shiny;


public static class PushServiceCollectionExtensions
{
    /// <summary>
    /// Adds Native Push Notification services without any background handling
    /// </summary>
    /// <param name="services"></param>
    /// <returns></returns>
    public static IServiceCollection AddPush(this IServiceCollection services)
    {
#if ANDROID
        // registers the PushManager - AddSingletonAsImplementedInterfaces doesn't de-duplicate, and every extra
        // registration runs the startup task and the activity hooks again (OnEntry twice per tap)
        if (!services.HasService<FirebaseConfig>())
            services.AddPush(new FirebaseConfig());
#elif PLATFORM
        if (!services.HasService<IPushManager>())
            services.AddSingletonAsImplementedInterfaces<PushManager>();
#endif
        return services;
    }


    /// <summary>
    /// Add push notifications with delegate
    /// </summary>
    /// <typeparam name="TDelegate"></typeparam>
    /// <param name="services"></param>
    /// <returns></returns>
    public static IServiceCollection AddPush<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.Interfaces)] TDelegate>(this IServiceCollection services) where TDelegate : class, IPushDelegate
    {
        services.AddSingletonAsImplementedInterfaces<TDelegate>();
        return services.AddPush();
    }

#if !PLATFORM
    /// <summary>
    /// Adds Web Push notification support to a Blazor WebAssembly PWA. Requires a VAPID public key.
    /// </summary>
    public static IServiceCollection AddPush(this IServiceCollection services, WebPushOptions options)
    {
        services.AddSingleton(options);
        services.AddSingletonAsImplementedInterfaces<BrowserPushManager>();
        services.AddLocalStorageKeyValueStore();
        return services;
    }


    /// <summary>
    /// Adds Web Push notification support to a Blazor WebAssembly PWA with a custom <see cref="IPushDelegate"/>.
    /// </summary>
    public static IServiceCollection AddPush<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.Interfaces)] TDelegate>(this IServiceCollection services, WebPushOptions options)
        where TDelegate : class, IPushDelegate
    {
        services.AddSingletonAsImplementedInterfaces<TDelegate>();
        return services.AddPush(options);
    }
#endif

#if ANDROID

    /// <summary>
    ///
    /// </summary>
    /// <param name="services"></param>
    /// <param name="config"></param>
    /// <returns></returns>
    public static IServiceCollection AddPush(this IServiceCollection services, FirebaseConfig config)
    {
        // the last config wins, and the PushManager is registered once however many AddPush overloads are called
        services.RemoveAll<FirebaseConfig>();
        services.AddSingleton(config);
        if (!services.HasService<IPushManager>())
            services.AddSingletonAsImplementedInterfaces<PushManager>();

        return services;
    }


    /// <summary>
    ///
    /// </summary>
    /// <typeparam name="TDelegate"></typeparam>
    /// <param name="services"></param>
    /// <param name="config"></param>
    /// <returns></returns>
    public static IServiceCollection AddPush<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.Interfaces)] TDelegate>(this IServiceCollection services, FirebaseConfig config)
        where TDelegate : class, IPushDelegate
    {
        services.AddSingletonAsImplementedInterfaces<TDelegate>();
        services.AddPush(config);
        return services;
    }
#endif
}
