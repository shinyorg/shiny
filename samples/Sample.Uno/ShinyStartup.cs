using Microsoft.Extensions.DependencyInjection;
using Shiny;

namespace Sample.Uno;


/// <summary>
/// The Shiny registrations every head shares - passed to <c>UseShiny</c> in <see cref="App.ConfigureApp"/>. It is the
/// Uno.Extensions container, so view models inject these like any other service.
/// </summary>
public static class ShinyStartup
{
    public static void Configure(IServiceCollection services)
    {
        services.AddSingleton<SampleState>();
        services.AddSingleton<IShinyStartupTask, StartupRecorder>();
        services.AddConnectivity();
        services.AddBattery();
#if ANDROID
        // Uno's Skia renderer does not re-host its window in a recreated activity, so a tap must bring the running
        // MainActivity forward (OnNewIntent) rather than clear the task and start a new one - Shiny's default
        // (NewTask | ClearTask) leaves a blank screen
        services.AddNotifications<SampleNotificationDelegate>(new Shiny.Notifications.AndroidConfiguration
        {
            LaunchActivityFlags = Android.Content.ActivityFlags.NewTask
                | Android.Content.ActivityFlags.ClearTop
                | Android.Content.ActivityFlags.SingleTop
        });
#elif PLATFORM
        services.AddNotifications<SampleNotificationDelegate>();
#endif
    }
}
