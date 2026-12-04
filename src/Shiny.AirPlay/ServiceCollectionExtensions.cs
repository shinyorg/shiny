using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Shiny.AirPlay;
using Shiny.AirPlay.Infrastructure;
using Shiny.Net.Discovery;

namespace Shiny;


/// <summary>Registers the AirPlay sender and receiver.</summary>
public static class AirPlayServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="IAirPlaySender"/> for discovering AirPlay devices and streaming audio to them.
    /// </summary>
    /// <remarks>
    /// <para>iOS / Mac Catalyst: Info.plist needs <c>NSLocalNetworkUsageDescription</c> and
    /// <c>NSBonjourServices</c> with <c>_raop._tcp</c>, <c>_airplay._tcp</c> and <c>_dacp._tcp</c>. iOS suspends
    /// the app in the background unless it is playing audio itself, which stops the stream.</para>
    /// <para>Android: the manifest needs <c>INTERNET</c>, <c>ACCESS_WIFI_STATE</c>,
    /// <c>CHANGE_WIFI_MULTICAST_STATE</c>, <c>FOREGROUND_SERVICE</c>, <c>FOREGROUND_SERVICE_MEDIA_PLAYBACK</c>,
    /// <c>WAKE_LOCK</c> and, for system audio, <c>RECORD_AUDIO</c> and <c>FOREGROUND_SERVICE_MEDIA_PROJECTION</c>.</para>
    /// <para>macOS: sandboxed apps need <c>com.apple.security.network.client</c> and
    /// <c>com.apple.security.network.server</c> (the remote control and timing ports are servers).</para>
    /// <para>Windows: the first session opens UDP ports, which shows a firewall prompt.</para>
    /// </remarks>
    public static IServiceCollection AddAirPlaySender(this IServiceCollection services)
    {
        services.AddAirPlayInfrastructure();
        services.TryAddSingleton<IAirPlayCredentialStore>(sp => new FileAirPlayCredentialStore(
            sp.GetRequiredService<IPlatform>()
        ));
        services.TryAddSingleton<IAirPlaySender>(sp => new AirPlaySender(
            sp.GetRequiredService<IAirPlayPlatform>(),
            sp.GetRequiredService<IMdnsManager>(),
            sp.GetRequiredService<IAirPlayCredentialStore>(),
            sp.GetRequiredService<ILoggerFactory>()
        ));
        return services;
    }


    /// <summary>
    /// Registers <see cref="IAirPlayReceiver"/>, which makes this device an AirPlay audio receiver.
    /// </summary>
    /// <remarks>
    /// <para>Registered on every platform so shared code compiles, but iOS reports
    /// <see cref="AirPlayReceiverCapabilities.None"/> and throws from <see cref="IAirPlayReceiver.Start"/>.</para>
    /// <para>Android: the manifest needs <c>INTERNET</c>, <c>ACCESS_WIFI_STATE</c>,
    /// <c>CHANGE_WIFI_MULTICAST_STATE</c>, <c>FOREGROUND_SERVICE</c>, <c>FOREGROUND_SERVICE_MEDIA_PLAYBACK</c>,
    /// <c>WAKE_LOCK</c> and <c>POST_NOTIFICATIONS</c>.</para>
    /// <para>Mac Catalyst / macOS: sandboxed apps need <c>com.apple.security.network.server</c> and
    /// <c>com.apple.security.network.client</c>, and <c>NSLocalNetworkUsageDescription</c> plus
    /// <c>NSBonjourServices</c> (<c>_raop._tcp</c>, <c>_airplay._tcp</c>, <c>_dacp._tcp</c>).</para>
    /// <para>Windows: starting the receiver shows a firewall prompt. Linux: automatic playback needs
    /// <c>libpulse-simple.so.0</c> (PulseAudio, or PipeWire's pipewire-pulse); use
    /// <see cref="AirPlayPlaybackMode.Manual"/> on a headless box without it.</para>
    /// </remarks>
    public static IServiceCollection AddAirPlayReceiver(this IServiceCollection services)
    {
        services.AddAirPlayInfrastructure();
        services.TryAddSingleton<IAirPlayReceiver>(sp => new AirPlayReceiver(
            sp.GetRequiredService<IAirPlayPlatform>(),
            sp.GetRequiredService<IMdnsManager>(),
            sp.GetRequiredService<ILoggerFactory>()
        ));
        return services;
    }


    static void AddAirPlayInfrastructure(this IServiceCollection services)
    {
        if (!services.Any(x => x.ServiceType == typeof(IMdnsManager)))
            services.AddMdns();

        // registered by factory rather than by type so nothing here needs reflection under AOT
#if ANDROID
        services.TryAddSingleton<IAirPlayPlatform>(sp => new AndroidAirPlayPlatform(
            sp.GetRequiredService<AndroidPlatform>(),
            sp.GetRequiredService<ILogger<AndroidAirPlayPlatform>>()
        ));
#elif IOS || MACCATALYST
        services.TryAddSingleton<IAirPlayPlatform>(sp => new AppleAirPlayPlatform(
            sp.GetRequiredService<ILogger<AppleAirPlayPlatform>>()
        ));
#elif MACOS
        services.TryAddSingleton<IAirPlayPlatform>(sp => new MacOSAirPlayPlatform(
            sp.GetRequiredService<ILogger<MacOSAirPlayPlatform>>()
        ));
#elif WINDOWS
        services.TryAddSingleton<IAirPlayPlatform>(sp => new WindowsAirPlayPlatform(
            sp.GetRequiredService<ILogger<WindowsAirPlayPlatform>>()
        ));
#else
        services.TryAddSingleton<IAirPlayPlatform>(sp => new NetAirPlayPlatform(
            sp.GetRequiredService<ILogger<NetAirPlayPlatform>>()
        ));
#endif
    }
}
