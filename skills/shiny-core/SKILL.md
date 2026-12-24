---
name: shiny-core
description: Core infrastructure, hosting, DI, key-value stores, lifecycle hooks, screen info and foldable posture, and platform abstractions for Shiny on .NET MAUI, Avalonia, Uno Platform, iOS, Android, Mac Catalyst, macOS, Windows, Linux, and Blazor WebAssembly
auto_invoke: true
triggers:
  - shiny core
  - shiny setup
  - shiny host
  - HostBuilder
  - IHost
  - IPlatform
  - IAppStartupInstaller
  - AddAppStartupInstaller
  - AppStartupOptions
  - AppStartupState
  - LinuxStartupMode
  - IStartupService
  - run at startup
  - launch at login
  - login item
  - autostart
  - systemd unit
  - DeviceFormFactor
  - CultureChanged
  - TimeZoneChanged
  - OpenAppSettings
  - DeviceManufacturer
  - DeviceModel
  - AppVersion
  - ApplicationIdentifier
  - UserAgent
  - UserAgentVersion
  - IKeyValueStore
  - IKeyValueStoreFactory
  - StoreKeys
  - AccessState
  - IScreenInfo
  - ScreenMetrics
  - DeviceOrientation
  - OrientationChanged
  - SetOrientation
  - ResetOrientation
  - IosOrientationLock
  - screen size
  - screen orientation
  - lock orientation
  - IScreenPosture
  - ScreenPosture
  - FoldState
  - FoldOrientation
  - HingeStatus
  - ScreenRect
  - ScreenSize
  - foldable
  - fold
  - hinge
  - posture
  - tabletop
  - book posture
  - dual screen
  - iPhone Duo
  - Pixel Fold
  - Jetpack WindowManager
  - viewport segments
  - device posture
  - BasePermission
  - IShinyStartupTask
  - ShinyLifecycleTask
  - IAndroidLifecycle
  - StartActivityForResult
  - StartIntentSenderForResult
  - ActivityResultReceived
  - ActivityResult
  - IOnActivityResult
  - IIosLifecycle
  - IMacLifecycle
  - UseShiny
  - AddShinyStores
  - AddGeneratedServices
  - Bind attribute
  - Service attribute
  - Singleton attribute
  - Scoped attribute
  - Transient attribute
  - NotifyPropertyChanged
  - key value store
  - settings store
  - secure store
  - platform abstraction
  - lifecycle hook
  - startup task
  - connectivity
  - IConnectivity
  - IBattery
  - BatteryPowerSource
  - EnergySaverStatus
  - AddConnectivity
  - AddBattery
  - thermal state
  - thermal throttling
  - IThermalMonitor
  - ThermalState
  - AddThermalMonitor
  - metered network
  - metered connection
  - IsMetered
  - expensive network
  - IsUnmeteredInternetAvailable
  - IRepository
  - IRepositoryEntity
  - Shiny.Core
  - Shiny.Core.Linux
  - Shiny.Core.Blazor
  - Shiny.Hosting.Maui
  - Shiny.Hosting.Native
  - Shiny.Hosting.Avalonia
  - Avalonia
  - AppBuilder
  - ShinyAvaloniaMainActivity
  - AvaloniaAppDelegate
  - Shiny.Hosting.Uno
  - Shiny.Hosting.Uno.WebAssembly
  - Uno Platform
  - Uno.Extensions.Hosting
  - IShinyUnoApplication
  - GetShinyBuilder
  - StartShiny
  - UseShinyWebAssembly
  - NativeApplication
  - ApplicationActivity
  - Shiny.Extensions.DependencyInjection
  - Shiny.Extensions.Stores
  - Shiny.Extensions.Configuration
  - remote configuration
  - IRemoteConfigurationProvider
  - AddRemote
  - AddRemoteWithCacheFile
  - GetRemoteConfigurationProvider
---

# Shiny Core

Shiny.Core is the foundational library for the Shiny ecosystem. It provides the hosting model, platform abstractions, lifecycle hooks, connectivity/battery monitoring, and the AOT-friendly type registry that all other Shiny modules build upon. Storage and DI registration are layered on via the `Shiny.Extensions.DependencyInjection` and `Shiny.Extensions.Stores` source-generated packages — these are pulled in transitively by `Shiny.Core` so you don't add them manually.

## When to Use This Skill

- The user needs to set up Shiny hosting in a MAUI, Avalonia, Uno Platform, native, Blazor, or Linux/macOS app
- The user asks about `IHost`, `HostBuilder`, or `UseShiny`
- The user needs key-value storage (`IKeyValueStore`, settings, secure store) via `Shiny.Extensions.Stores`
- The user wants source-generated persistence with `[Bind]` partial properties or a service-attributed DI registration with `[Service]` / `[Singleton]` / `[Scoped]` / `[Transient]`
- The user asks about platform abstractions (`IPlatform`, directories, main thread invocation)
- The user needs Android, iOS, or macOS lifecycle hooks (`IAndroidLifecycle`, `IIosLifecycle`, `IMacLifecycle`)
- The user needs startup tasks (`IShinyStartupTask`, `ShinyLifecycleTask`)
- The user asks about `AccessState`, permission handling, or `PermissionException`
- The user needs network connectivity monitoring (`IConnectivity`, including metered networks via `IsMetered`) or battery status (`IBattery`)
- The user wants to back off work while the device is hot (`IThermalMonitor`, `ThermalState`)
- The user needs an entity repository (`IRepository`, `IRepositoryEntity`) — provided by `Shiny.Extensions.Stores`
- The user asks about remote configuration (`IRemoteConfigurationProvider`) or `Shiny.Extensions.Configuration`
- The user needs observable collections (`INotifyReadOnlyCollection<T>`, `INotifyCollectionChanged<T>`, `BindingList<T>`)

## Library Overview

| Item       | Value                           |
|------------|---------------------------------|
| NuGet      | `Shiny.Core` (pulls in `Shiny.Extensions.DependencyInjection` + `Shiny.Extensions.Stores`) |
| Namespace  | `Shiny`, `Shiny.Hosting`, `Shiny.Net`, `Shiny.Power`, `Shiny.Collections`, `Shiny.Extensions.Stores` (storage), `Shiny.Extensions.Configuration` (remote config) |
| Platforms  | iOS, tvOS, Mac Catalyst, macOS, Android, Windows, Linux, Blazor WebAssembly, plain .NET |

### tvOS

tvOS reuses the iOS platform layer wholesale — the same `ShinyAppDelegate` (from `Shiny.Hosting.Native`), `IosPlatform`, `IosLifecycleExecutor` and `IIosLifecycle.*` hooks. There is no tvOS-specific hosting code to write, and **there is no MAUI on tvOS**, so a tvOS head always hosts through `Shiny.Hosting.Native` — never generate `UseShiny()` / `MauiProgram.cs` guidance for tvOS.

Two Core APIs differ on tvOS:

- **`IIosLifecycle.INotificationHandler` does not exist on tvOS.** A tvOS notification can only change the app icon badge, so there is no `UNNotificationResponse` and nothing is presented in the foreground. Code implementing it must be inside `#if !TVOS`.
- **`IBattery` reports `BatteryState.Full` / `Level` 1.0 / `PowerSource` AC / `EnergySaverStatus` Off permanently.** An Apple TV is mains powered and `UIDevice` carries no battery API on tvOS. `IBattery.Changed` never fires there.

A complete UIKit tvOS host is in `samples/Sample.tvOS` — use its `AppDelegate` as the shape for tvOS hosting guidance.

Modules with a `net11.0-tvos` target: `Shiny.Core`, `Shiny.Hosting.Native`, `Shiny.BluetoothLE`, `Shiny.Net.Discovery`, `Shiny.Jobs`, `Shiny.Net.Http`, `Shiny.Push`, `Shiny.ScreenRecorder`, `Shiny.Data.Sync`. Modules with **no** tvOS target, because Apple withholds the underlying API: `Shiny.BluetoothLE.Hosting` (no peripheral role), `Shiny.Net.Wifi` (no NetworkExtension hotspot APIs), `Shiny.Gps` / `Shiny.Geofencing` / `Shiny.Locations` (no `CLMonitor` geofencing), `Shiny.Notifications`, `Shiny.Contacts`, `Shiny.Calendar`.

### Companion Libraries

| NuGet | Namespace | Purpose |
|-------|-----------|---------|
| `Shiny.Hosting.Maui` | `Shiny` | MAUI hosting integration (`UseShiny`) |
| `Shiny.Hosting.Native` | `Shiny` | Native hosting base classes (`ShinyAppDelegate`, `ShinyAndroidApplication`, `ShinyAndroidActivity`) |
| `Shiny.Hosting.Avalonia` | `Shiny` | Avalonia hosting (`AppBuilder.UseShiny`, `ShinyAvaloniaMainActivity`) |
| `Shiny.Hosting.Uno` | `Shiny` | Uno Platform hosting over Uno.Extensions.Hosting (`IHostBuilder.UseShiny`, `IShinyUnoApplication`, `GetShinyBuilder`, Android `StartShiny<TApp>`) |
| `Shiny.Hosting.Uno.WebAssembly` | `Shiny` | `IJSRuntime` for Shiny's browser modules on Uno's WebAssembly head (`UseShinyWebAssembly`) |
| `Shiny.Extensions.DependencyInjection` | `Shiny` | Source-generated `[Service]` / `[Singleton]` / `[Scoped]` / `[Transient]` DI registration. Pulled in by `Shiny.Core`. |
| `Shiny.Extensions.Stores` | `Shiny.Extensions.Stores` | `IKeyValueStore`, `IRepository`, source-generated `[Bind]` partial-property persistence, static `Shiny.Stores.Default/Secure` accessor. Pulled in by `Shiny.Core`. |
| `Shiny.Extensions.Serialization` | `Shiny.Extensions.Serialization` | AOT-safe System.Text.Json serializer extensions used by Shiny modules |
| `Shiny.Extensions.Configuration` | `Shiny.Extensions.Configuration` | Remote configuration provider and platform preferences |

## Setup

### MAUI Setup

In `MauiProgram.cs`, call `UseShiny()` on the `MauiAppBuilder`. This registers all core infrastructure services, the platform key/value stores, and lifecycle wiring automatically:

```csharp
using Shiny;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder
            .UseMauiApp<App>()
            .UseShiny(); // Registers Shiny core services, stores, and lifecycle hooks

        // Register your own services from [Service]/[Singleton]/[Scoped]/[Transient] attributes
        builder.Services.AddGeneratedServices();

        // Add device monitoring (these are no-ops if already registered)
        // Optional on platform TFMs: AddJob / AddHttpTransfers / AddDataSync add them automatically.
        builder.Services.AddConnectivity();
        builder.Services.AddBattery();

        return builder.Build();
    }
}
```

`UseShiny()` also covers macOS (AppKit) MAUI apps built on `Microsoft.Maui.Platforms.MacOS` - `Shiny.Hosting.Maui` ships a `net11.0-macos` target, so call it after `UseMauiAppMacOS<App>()` like any other head. Never hand-roll an `IMauiInitializeService` that news up `Shiny.Hosting.Host` or call `AddShinyCoreServices()` yourself - that is what `UseShiny()` does. (Doing both is harmless - `Host.Run()` ignores a second run over the same service provider and `AddShinyCoreServices()` is idempotent - but it is dead code.) The macOS MAUI backend has no lifecycle events for remote notifications, so a macOS head that **uses push** forwards `application:didRegisterForRemoteNotificationsWithDeviceToken:` and friends from its `MacOSMauiApplication` subclass to `Host.Lifecycle` (see `samples/Sample.MacOS/Main.cs`). Only add those methods when the app actually uses push - implementing them is what tells Apple the app uses push, and App Review flags apps that implement them without it. Shiny deliberately ships no base delegate that overrides them.

### Avalonia Setup

Reference `Shiny.Hosting.Avalonia` (Avalonia 12+). `AppBuilder.UseShiny(Action<HostBuilder>?)` builds and runs the Shiny host in Avalonia's `AfterPlatformServicesSetup` - before the `Application` is created - so `Host.Current` / `Host.ServiceProvider` are ready in `Initialize()` and `OnFrameworkInitializationCompleted()`. Avalonia has no DI container of its own, so the services Shiny builds are the app's container: register your own services in the same callback and resolve them through `Host.ServiceProvider`. Put the registrations in one static method every head shares:

```csharp
public static class ShinyStartup
{
    public static void Configure(HostBuilder builder)
    {
        builder.Services.AddConnectivity();
#if PLATFORM
        builder.Services.AddNotifications<MyNotificationDelegate>();
#endif
    }
}

// desktop - Program.cs
public static AppBuilder BuildAvaloniaApp() => AppBuilder
    .Configure<App>()
    .UsePlatformDetect()
    .UseShiny(ShinyStartup.Configure);

// Android - Avalonia runs CustomizeAppBuilder from Application.OnCreate, so Shiny is up for background launches too
[Application]
public class MainApplication : AvaloniaAndroidApplication<App>
{
    public MainApplication(IntPtr handle, JniHandleOwnership ownership) : base(handle, ownership) { }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
        => base.CustomizeAppBuilder(builder).UseShiny(ShinyStartup.Configure);
}

[Activity(MainLauncher = true, LaunchMode = LaunchMode.SingleTop, Theme = "@style/Theme.AppCompat.DayNight.NoActionBar")]
public class MainActivity : ShinyAvaloniaMainActivity { }

// iOS - Avalonia runs CustomizeAppBuilder from didFinishLaunching
[Register("AppDelegate")]
public class AppDelegate : AvaloniaAppDelegate<App>
{
    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
        => base.CustomizeAppBuilder(builder).UseShiny(ShinyStartup.Configure);

    // only when the app uses Shiny.Net.Http background transfers
    [Export("application:handleEventsForBackgroundURLSession:completionHandler:")]
    public void HandleEventsForBackgroundUrl(UIApplication application, string sessionIdentifier, Action completionHandler)
        => Host.Lifecycle.OnHandleEventsForBackgroundUrl(sessionIdentifier, completionHandler);
}
```

- **Android:** the main activity must derive from `ShinyAvaloniaMainActivity` (or override `OnCreate`, `OnNewIntent`, `OnActivityResult` and `OnRequestPermissionsResult` on an `AvaloniaMainActivity` and forward each to `Host.Lifecycle`). Without the permission forward every Shiny permission request hangs; without `OnCreate` / `OnNewIntent` notification taps never reach their delegate. On Android, set `IActivityApplicationLifetime.MainViewFactory` in `OnFrameworkInitializationCompleted` rather than creating the view eagerly - the process may have been started in the background.
- **iOS:** foreground/background and notification taps need no code. Push methods (`application:didRegisterForRemoteNotificationsWithDeviceToken:`, `...didFailToRegister...`, `application:didReceiveRemoteNotification:fetchCompletionHandler:`) are `[Export]`ed on the app's own `AvaloniaAppDelegate<TApp>` subclass **only when the app uses push**, forwarding to `Host.Lifecycle` - Shiny ships no delegate base for them. Avalonia's `ContinueUserActivity` is non-virtual and Avalonia 12 is scene-based, so `IIosLifecycle.IContinueActivity` handlers are not reached.
- **Desktop:** an Avalonia desktop head is plain `net11.0`, so it gets `NetPlatform` (not `MacPlatform` / `WindowsPlatform`) and the plain .NET module implementations; `UseShiny` points `NetPlatform.MainThreadHandler` at `Dispatcher.UIThread`. A head that targets `net11.0-windows10.0.19041.0` gets `WindowsPlatform` instead, with its `MainThreadHandler` set the same way.

A complete three-head sample is `samples/Sample.Avalonia`.

### Uno Platform Setup

Reference `Shiny.Hosting.Uno` (Uno.Sdk 7+ with the `Hosting` feature - Uno 7 is the first with net11.0). Shiny runs **inside the Uno.Extensions.Hosting container** - there is one container, so view models and app services inject Shiny services like any other. `IHostBuilder.UseShiny(Action<IServiceCollection>?)` adds Shiny's core services and starts the Shiny host through Uno's `IServiceInitialize` the moment the container is built (started or not). The app's `App` implements `IShinyUnoApplication`; its **static** `ConfigureApp(IApplicationBuilder)` holds everything the template does between `CreateBuilder(args)` and `NavigateAsync`, and `OnLaunched` calls `this.GetShinyBuilder(args)` in place of `this.CreateBuilder(args)`:

```csharp
public partial class App : Application, IShinyUnoApplication
{
    protected Window? MainWindow { get; private set; }
    protected IHost? Host { get; private set; }

    // once per process - on Android from Application.OnCreate (possibly a background start): no UI here
    public static void ConfigureApp(IApplicationBuilder builder) => builder
        .UseToolkitNavigation()
        .Configure(host => host                         // never Configure((host, window) => ...) - throws on Android
            .UseNavigation(RegisterRoutes)
#if __WASM__
            .UseShinyWebAssembly()                      // Shiny.Hosting.Uno.WebAssembly, WASM head only
#endif
            .UseShiny(services =>
            {
                services.AddConnectivity();
                services.AddNotifications<MyNotificationDelegate>();
            })
        );

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var builder = this.GetShinyBuilder(args);       // NOT this.CreateBuilder(args)
        MainWindow = builder.Window;
        Host = await builder.NavigateAsync<Shell>();    // returns the host already built on Android
    }
}

// Android - Platforms/Android/Main.Android.cs
[global::Android.App.Application(Theme = "@style/AppTheme")]
public class Application : Microsoft.UI.Xaml.NativeApplication
{
    public Application(IntPtr javaReference, JniHandleOwnership transfer)
        : base(() => new App(), javaReference, transfer) { }

    public override void OnCreate()
    {
        base.OnCreate();
        this.StartShiny<App>();     // builds the host before any activity - jobs/push/geofences in the background
    }
}

[Activity(MainLauncher = true, LaunchMode = LaunchMode.SingleTop, ConfigurationChanges = global::Uno.UI.ActivityHelper.AllConfigChanges)]
public class MainActivity : Microsoft.UI.Xaml.ApplicationActivity
{
    protected override void OnCreate(Bundle? bundle) { base.OnCreate(bundle); Host.Lifecycle.OnActivityOnCreate(this, bundle); }
    protected override void OnNewIntent(Intent? intent) { base.OnNewIntent(intent); Host.Lifecycle.OnNewIntent(this, intent); }
    protected override void OnActivityResult(int requestCode, [GeneratedEnum] Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        Host.Lifecycle.OnActivityResult(this, requestCode, resultCode, data);
    }
    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, [GeneratedEnum] Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        Host.Lifecycle.OnRequestPermissionsResult(this, requestCode, permissions, grantResults);
    }
}
```

- **Why the Android hook:** Uno calls `OnLaunched` only once an `ApplicationActivity` starts, and with the Skia renderer (the Uno template default) it does not even create the App until then. A host built only in `OnLaunched` never exists when Android starts the process for a job, push or geofence. `StartShiny<App>()` builds it in `Application.OnCreate`; `GetShinyBuilder` later returns the same builder, window and host.
- **No Shiny base classes on Android:** `NativeApplication` / `ApplicationActivity` are different types (different assemblies) under the Skia and native renderers, so the app keeps its own subclasses and adds the one `StartShiny` line plus the four activity forwards. Without the permission forward every Shiny permission request hangs; without `OnCreate` / `OnNewIntent` notification taps never reach their delegate.
- **Notification taps under the Skia renderer:** Uno Skia does not re-host its window in a recreated activity, and Shiny's default launch flags (`NewTask | ClearTask`) recreate it - a blank screen after the tap. Register `AddNotifications<TDelegate>(new AndroidConfiguration { LaunchActivityFlags = ActivityFlags.NewTask | ActivityFlags.ClearTop | ActivityFlags.SingleTop })` in the Android head.
- **The builder:** `GetShinyBuilder` returns Shiny's own `IApplicationBuilder` (same `CreateDefaultBuilder` + delegates as Uno's). `Build()` builds once; `App` / `Arguments` are filled in by `OnLaunched` (read launch args from `OnLaunched`'s `args`). `Configure((host, window) => ...)` throws when built from Android's `OnCreate` (no window yet) - resolve the scoped `Window` navigation registers instead. Uno's `ApplicationBuilder.OnCreate` dev-tooling hook does not fire.
- **iOS:** no Shiny code - Uno calls `OnLaunched` from `didFinishLaunching` (background launches included). Uno's `Application` is the `UIApplicationDelegate`, so push methods are `[Export]`ed on `App` (under `#if __IOS__`) **only when the app uses push**.
- **Desktop (Skia) / WebAssembly:** plain `net11.0` - `NetPlatform` and the plain .NET module implementations; Shiny's main thread is Uno's `DispatcherQueue` (also on the Windows head, via `WindowsPlatform`). `AddBattery()` registers nothing on macOS/Windows desktop - resolve `IBattery` optionally.
- **WebAssembly:** Shiny's browser modules are written against Blazor's `IJSRuntime`. Reference `Shiny.Hosting.Uno.WebAssembly` from the `net11.0-browserwasm` head only and call `UseShinyWebAssembly()` (a no-op outside the browser). It registers an `IJSRuntime` over the runtime's `[JSImport]`/`[JSExport]` interop + Microsoft.JSInterop's JS dispatcher (module imports, in-process object references, `DotNetObjectReference` callbacks, `IJSStreamReference.OpenReadStreamAsync` and `DotNetStreamReference` arguments) and an `IStartupService` that holds the first navigation until the browser monitors load - the Uno equivalent of Blazor's `await services.UseShiny()`.
- **View models:** Uno navigation can construct them off the UI thread (it does on Android) - marshal with the injected `Uno.Extensions.IDispatcher`, not `DispatcherQueue.GetForCurrentThread()`.

A complete four-head sample (Android, iOS, Skia desktop, WebAssembly) is `samples/Sample.Uno`.

### Native (Non-MAUI) Setup

For native iOS apps, inherit from `ShinyAppDelegate`:

```csharp
[Register("AppDelegate")]
public class AppDelegate : ShinyAppDelegate
{
    protected override IHost CreateShinyHost()
    {
        var builder = HostBuilder.Create();
        // Register services on builder.Services
        return builder.Build();
    }
}
```

For native Android apps, inherit from `ShinyAndroidApplication` and use `ShinyAndroidActivity`:

```csharp
[Application]
public class MainApplication : ShinyAndroidApplication
{
    public MainApplication(IntPtr handle, JniHandleOwnership transfer) : base(handle, transfer) {}

    protected override IHost CreateShinyHost()
    {
        var builder = HostBuilder.Create();
        // Register services on builder.Services
        return builder.Build();
    }
}

[Activity(MainLauncher = true)]
public class MainActivity : ShinyAndroidActivity { }
```

### Linux / macOS / plain .NET Setup

There are **no** `Shiny.Core.Linux` or `Shiny.Core.Blazor` packages any more - `Shiny.Core`'s plain `net11.0` build carries the Linux and Blazor WebAssembly implementations and `AddConnectivity()` / `AddBattery()` pick one at runtime with `OperatingSystem.IsBrowser()` / `OperatingSystem.IsLinux()`. On plain .NET, `IConnectivity` is the browser monitor on Blazor and `System.Net.NetworkInformation` everywhere else; `IBattery` is the browser Battery Status API on Blazor, sysfs on Linux, and **not registered** on plain .NET for Windows or macOS (register your own if a module such as `AddJob` needs one). A Linux GTK **MAUI** app (`Microsoft.Maui.Platforms.Linux.Gtk4`) uses `UseShiny()` from `Shiny.Hosting.Maui` like any other MAUI head - call it after `AddLinuxGtk4Essentials()`; it runs the host and points `NetPlatform.MainThreadHandler` at the GTK MAUI dispatcher. A console, service or non-MAUI GTK app uses the same `HostBuilder.Create()` flow. Modules that need device monitoring (`AddJob`, `AddHttpClientTransfers`, `AddDataSync`) add it themselves on every target.

### Blazor WebAssembly Setup

For Blazor WASM, reference `Shiny.Core` (its JS modules are served from `_content/Shiny.Core/`), call `builder.Services.AddShinyCoreServices()` (namespace `Shiny.Infrastructure`) to register `IPlatform` (`NetPlatform`) - nothing else does on plain `net11.0` - and call `AddConnectivity()` / `AddBattery()` to wire navigator-based monitoring. `NetPlatform.UserAgent` / `UserAgentVersion` give the browser user agent and a best-effort parsed browser version (null outside a browser); inject `NetPlatform` for them. These, plus `IPlatform.AppVersion` / `CultureChanged` / `TimeZoneChanged`, replace the members of `Shiny.Extensions.BlazorHosting`'s `IAppSupport`; its screen and viewport sizes are now `IScreenInfo.Metrics` and `BrowserScreenInfo.ViewportWidth` / `ViewportHeight` (namespace `Shiny.Infrastructure`), so nothing is left of it. Both monitors load a JS module before they can report anything, so they self-start on the first property read or `Changed` subscription and report `Unknown` until that completes. **Always** call `await host.Services.UseShiny()` after `Build()` and before `RunAsync()` - it runs the Shiny host (every `IShinyStartupTask`, including the in-process job runner, which otherwise never starts) and then starts the monitors up front. Only Chromium-based browsers expose the Network Information and Battery Status APIs — elsewhere `ConnectionTypes` and `BatteryState` stay `Unknown` (`Access` still works, it is `navigator.onLine`). Storage comes from `Shiny.Extensions.Stores` (its `net11.0` build includes the localStorage stores - `AddLocalStorageKeyValueStore()` / `AddLocalStorageRepository()`; `Shiny.Extensions.Stores.Web` no longer exists) and needs a call to `host.Services.UseShinyStores()` after `Build()` so the static `Shiny.Stores` accessor snapshots the `IJSRuntime`-backed `LocalStorageKeyValueStore`.

### Replacing IConnectivity / IBattery

Modules that depend on device monitoring add it for you on every target: `AddJob` adds both, `AddHttpTransfers` / `AddHttpClientTransfers` / `AddDataSync` add `IConnectivity`, and the Blazor `AddBlazorHttpTransfers` / `AddBlazorDataSync` add both. None of them replace an existing registration, so to substitute your own implementation register it **before** the module call:

```csharp
builder.Services.AddSingleton<Shiny.Net.IConnectivity, MyConnectivity>(); // first - wins
builder.Services.AddSingleton<Shiny.Power.IBattery, MyBattery>();
builder.Services.AddJob<MyJob>();                                          // TryAdd skips its defaults
```

Registering yours after the module call adds a second descriptor; `GetService` returns the last one, but anything enumerating `IEnumerable<IConnectivity>` sees both, so always register first.

## Code Generation Instructions

When generating code that uses Shiny.Core, follow these conventions:

1. **Always call `UseShiny()`** in MAUI apps or inherit the proper native base classes. This is required before any Shiny module works.
2. **Register your own services via attributes from `Shiny.Extensions.DependencyInjection`** — `[Service(ServiceLifetime.Singleton)]`, or the shortcuts `[Singleton]`, `[Scoped]`, `[Transient]`. The source generator emits `services.AddGeneratedServices()` — call it once during host build. Multiple interfaces, keyed services, and open generics are honoured automatically.
3. **Use the `[Bind]` partial-property pattern from `Shiny.Extensions.Stores`** for persisted settings instead of an `INotifyPropertyChanged` base class. The generator emits getters/setters that round-trip through the store with zero reflection — fully AOT/trim safe.
4. **Implement `IShinyStartupTask`** for code that should run immediately after the DI container is built. Register it with `services.AddSingleton<IShinyStartupTask, MyTask>()` or tag it `[Singleton]` and explicitly add the `IShinyStartupTask` interface.
5. **Inherit `ShinyLifecycleTask`** for startup tasks that also need foreground/background application-lifecycle events. It composes `IAndroidLifecycle.IApplicationLifecycle`, `IIosLifecycle.IApplicationLifecycle`, `IMacLifecycle.IApplicationLifecycle`, and `IShinyStartupTask` into one base class.
6. **Implement `IAndroidLifecycle.*`, `IIosLifecycle.*`, or `IMacLifecycle.*` sub-interfaces** for platform-specific lifecycle hooks. Register them in DI and the lifecycle executor dispatches to them automatically.
   - **Android activity results:** to start an activity and get its answer (role request, settings screen, consent dialog), use `await androidPlatform.StartActivityForResult(intent, ct)`, which returns `ActivityResult(Activity, RequestCode, ResultCode, Data)` with `IsOk`; a system service that hands back an `IntentSender` (CompanionDeviceManager) goes through `await androidPlatform.StartIntentSenderForResult(sender, ct)`, same result. Every forwarded result is also raised as `AndroidPlatform.ActivityResultReceived` and dispatched to `IAndroidLifecycle.IOnActivityResult`. Shiny.Hosting.Maui forwards results automatically; Shiny.Hosting.Native needs the activity to derive from `ShinyAndroidActivity`. Never generate a transparent "result" activity of your own.
7. **Inject a keyed `IKeyValueStore` from `Shiny.Extensions.Stores`** via `[FromKeyedServices(StoreKeys.Default)] IKeyValueStore store` (or `StoreKeys.Secure`). The store factory is also available via `IKeyValueStoreFactory.Get(alias)`.
8. **Use the static `Shiny.Stores.Default` / `Shiny.Stores.Secure` accessors** for one-off reads/writes outside DI contexts — the accessor self-bootstraps on first use after `AddShinyStores()` has run (call `host.Services.UseShinyStores()` after `Build()` on Blazor WASM).
9. **Use `IPlatform`** to access `AppData`, `Cache`, `Public` directories and `InvokeOnMainThread()`, and for device/app info: `AppVersion`, `ApplicationIdentifier` (`string?` - bundle identifier on Apple, package name on Android, package identity name on packaged Windows, Flatpak app ID / Snap name on Linux; null when there is no such identity, so always null-check it), `DeviceManufacturer`, `DeviceModel`, `PlatformVersion`, `Platform` (`Android`, `iOS`, `MacCatalyst`, `tvOS`, `macOS`, `Windows`, `Linux`, `Browser`), `DeviceFormFactor` (`Shiny.DeviceFormFactor` - `Unknown`, `Phone`, `Tablet`, `Desktop`, `TV`, `Watch`, `Car`; named so it never collides with MAUI's `Microsoft.Maui.Devices.DeviceIdiom` - do not generate `DeviceIdiom` against `IPlatform`), `CurrentCulture` / `CultureChanged`, `CurrentTimeZone` / `TimeZoneChanged` (native listeners start with the first subscriber; raised off the UI thread - marshal before touching UI) and `OpenAppSettings()`. These are implemented natively with no MAUI, and replace the members removed from `Shiny.Extensions.MauiHosting`'s `IAppSupport` - never generate them against `IAppSupport`.
10. **Use `IScreenInfo`** (registered by every host, like `IPlatform`) for the main display and orientation - it replaces `IAppSupport.CurrentOrientation` / `OrientationChanged` / `SetOrientation` / `ResetOrientation` from `Shiny.Extensions.MauiHosting` and the Blazor screen sizes. `Metrics` is a `ScreenMetrics(Width, Height, Density, Orientation, RefreshRate)` snapshot in physical pixels (`WidthIndependent` / `HeightIndependent` divide by density); `MetricsChanged` / `OrientationChanged` start watching with the first subscriber and may be raised off the UI thread. The orientation enum is `Shiny.DeviceOrientation` (`Unknown`, `Portrait`, `Landscape`) - **not** MAUI's `DisplayOrientation` and not Android's `ScreenOrientation`. `SetOrientation(...)` returns whether it applied: Android uses the current Activity; iOS 16+ needs the app delegate to return `Shiny.IosOrientationLock.Supported` from `application:supportedInterfaceOrientationsForWindow:` to hold it; Windows sets the auto-rotation preference (tablets only); Blazor only locks a full-screen page or installed app; Mac Catalyst, macOS, tvOS and Linux return false. Linux and console hosts report `ScreenMetrics.Empty`.
11. **Use `IScreenPosture`** (registered by every host, separate from `IScreenInfo`) for foldables - Android foldables (Jetpack WindowManager, current Activity), iPhone Duo (iOS 27.1+, key window; not Mac Catalyst) and Chromium on Blazor WASM (Device Posture + Viewport Segments). `Current` is a `ScreenPosture(State, Orientation, Fold, IsSeparating, Hinge, HingeAngleDegrees, Occlusions)`: `FoldState` is `None` (no fold in the window - a non-folding device, a foldable shown closed on its outer screen, or a window that does not reach the fold), `Flat` or `HalfOpen`; `FoldOrientation.Vertical` is book (left/right panes) and `Horizontal` is tabletop (top/bottom); `Fold` is a `ScreenRect?` in **window coordinates, dp / points / CSS px** and is null unless the fold divides the window. Lay out two panes when `IsSeparating` is true and use `posture.Segments(new ScreenSize(w, h))` for the two rectangles (null when nothing separates them); `IsTabletop` / `IsBook` are shortcuts. Decide layout from `State` / `Fold` only - `HingeAngleDegrees` (iOS only) is for live effects, and `Hinge` is `Unknown` on Android whenever the fold is not in the window. `Occlusions` are the iPhone Duo camera housings (empty elsewhere). `Changed` starts watching with the first subscriber and is raised on the main thread on Android/iOS. `IsSupported` says whether the platform can report posture, **not** whether the device folds - `SupportedPostures` is empty until a fold/hinge is known. The geometry types are `Shiny.ScreenRect` / `Shiny.ScreenSize` - never generate `Rect` / `Size` against this API (those are MAUI's `Microsoft.Maui.Graphics` types). On Android posture only streams live when the Activity handles `ScreenSize | SmallestScreenSize | ScreenLayout | Orientation` config changes (MAUI's template `MainActivity` does). On Blazor call `UseShiny()` so the JS module is loaded before the first read; CSS-only layouts can use `@media (device-posture: folded)` / `env(viewport-segment-*)` instead.

```csharp
public class TwoPaneViewModel(IScreenPosture posture) : IDisposable
{
    public void Start() => posture.Changed += OnPosture;          // raised on the main thread (Android/iOS)
    void OnPosture(object? sender, ScreenPosture p)
    {
        if (p.Segments(new ScreenSize(windowWidth, windowHeight)) is { } panes)
            ShowTwoPanes(panes.First, panes.Second, tabletop: p.IsTabletop);
        else
            ShowOnePane();
    }
    public void Dispose() => posture.Changed -= OnPosture;
}
```
10. **Use `IAppStartupInstaller`** (register with `services.AddAppStartupInstaller(o => ...)`) to put the app in the OS launch-at-login list: `HKCU\...\Run` on unpackaged Windows, `SMAppService` login items on macOS 13+ / Mac Catalyst 16+, and on Linux an XDG autostart entry or a systemd unit chosen by `AppStartupOptions.LinuxMode` (`XdgAutostart`, `SystemdGraphicalSession`, `SystemdUser`, `SystemdSystem` - the last needs root). Check `IsSupported` before showing a toggle; `Register()` returns the state the OS settled on (`Enabled`, `DisabledByUser`, `DisabledByPolicy`, `RequiresApproval` on macOS) - bind UI to that or a fresh `GetState()`, never cache it, and call `OpenSettings()` when the user has to finish in the OS. Android/iOS/tvOS report `NotSupported`. It replaces `Shiny.Extensions.MauiHosting`'s `IStartupService` / `AddStartupService` - never generate those.
11. **Use `AccessState` enum** and `state.Assert()` extension method to validate permissions before proceeding with platform operations.
12. **Use the `Changed` C# events on `IConnectivity`, `IBattery` and `IThermalMonitor`** to react to network or battery state — these are no longer observable. Rx has been removed from `Shiny.Core` and `Shiny.Jobs`; only `Shiny.BluetoothLE` retains reactive streams. Subscribe with `+= handler` and unsubscribe in your `Dispose` / page-leave hook.
13. **Use `IRepository`** for entity persistence, with entities implementing `IRepositoryEntity` (must have an `Identifier` property). The default implementation is a filesystem JSON store registered by `services.AddDefaultRepository()` and used internally by Locations, Notifications, and HTTP Transfers.
14. **Metered vs constrained are separate questions.** `IConnectivity.IsMetered` means the connection costs money or data allowance (cellular, a hotspot, a Wi-Fi network the user marked metered, browser Data Saver); `NetworkAccess.ConstrainedInternet` means Low Data Mode or roaming. For "wait for a cheap connection" use `connectivity.IsUnmeteredInternetAvailable()` (or `IsInternetAvailable(InternetAccess.Unmetered)`), never `ConnectionTypes.HasFlag(ConnectionTypes.Wifi)` - Wi-Fi can be metered and Ethernet is not Wi-Fi. `IsMetered` is a default interface member, so an `IConnectivity` written before it existed still compiles and reports cellular as metered. The Shiny HttpClient transfer loop (`UseMeteredConnection`), Data Sync (`SyncEndpoint.UseMeteredConnection`) and unmetered jobs all key off it.
15. **Use `IThermalMonitor`** (`services.AddThermalMonitor()`) to postpone optional work while the device is throttling: `monitor.IsThrottled()` is true at `ThermalState.Serious` and `Critical`. Apple reads `NSProcessInfo.ThermalState`, Android 10+ `PowerManager.CurrentThermalStatus`; Windows, Linux, the browser, plain .NET and Android < 10 report `ThermalState.Unknown` (never throttled) and never raise `Changed`. It is a separate interface rather than part of `IBattery`, and nothing registers it for you - call `AddThermalMonitor()` yourself.
16. **For Blazor WASM**, call `host.Services.UseShinyStores()` immediately after `builder.Build()` so the static `Shiny.Stores` accessor captures the DI-resolved `LocalStorageKeyValueStore` (it needs `IJSRuntime`).

### Conventions

- Shiny services are typically singletons; the `[Singleton]` attribute is the right default.
- Persisted settings classes should be `partial class` with `[Bind]` partial properties from `Shiny.Extensions.Stores`.
- Place startup tasks in a `Tasks/` or `Infrastructure/` folder.
- Place settings classes in a `Settings/` or `Models/` folder.
- Always handle `AccessState.Denied`, `AccessState.Disabled`, and `AccessState.NotSetup` gracefully.
- `IBattery.Level` is always 0.0-1.0; a machine without a battery reports 1.0 with `Status` `None` (Windows desktops included). A battery on external power but held below full (a Windows charge limit) is `NotCharging`, not `Full` - `IsPluggedIn()` counts both. Linux finds the system battery by its sysfs `type` (not only `BAT*` names) and ignores peripheral batteries.
- `IBattery` covers what .NET MAUI Essentials' `IBattery` does — `PowerSource` and `EnergySaverStatus` alongside `Status` / `Level` — so prefer it over Essentials when you want battery state without a MAUI dependency (a Linux or console host, a library).
- Prefer C# events on Shiny.Core abstractions (`IConnectivity.Changed`, `IBattery.Changed`) over Rx — Rx is intentionally absent from Core.
- Extension methods in `Shiny` namespace are available when the appropriate package is referenced.

## Namespace Ambiguities with MAUI

When using Shiny in a MAUI app, several Shiny types collide with MAUI implicit usings. **Do NOT add all Shiny namespaces as global usings.** Use explicit namespaces or FQNs for these:

| Type | Shiny Namespace | MAUI Namespace | Resolution |
|------|----------------|----------------|------------|
| `IConnectivity` | `Shiny.Net` | `Microsoft.Maui.Networking` | Use `Shiny.Net.IConnectivity` FQN |
| `IBattery` | `Shiny.Power` | `Microsoft.Maui.Devices` | Use `Shiny.Power.IBattery` FQN |
| `BatteryState`, `BatteryPowerSource`, `EnergySaverStatus` | `Shiny.Power` | `Microsoft.Maui.Devices` | Use `Shiny.Power.*` FQN (in the global namespace in 5.7.1 only — see below) |
| `DeviceInfo` | `Shiny.BluetoothLE` | `Microsoft.Maui.Devices` | Use FQN for whichever you need |
| `Permissions` (Windows only) | `Shiny` | `Microsoft.Maui.ApplicationModel` | Use the `Microsoft.Maui.ApplicationModel.Permissions` FQN |

**Safe global usings** (won't conflict with MAUI):
```csharp
global using Shiny;
global using Shiny.Extensions.Stores;   // IKeyValueStore, StoreKeys, [Bind]
global using Shiny.Jobs;
global using Shiny.Locations;
global using Shiny.BluetoothLE;
// Do NOT globally use: Shiny.Net, Shiny.Power, Shiny.Notifications, Shiny.Push, Shiny.BluetoothLE.Hosting
```

**Shiny 5.7.1 only:** `BatteryState`, `BatteryPowerSource`, `EnergySaverStatus` (Core), `AccessRequestFlags` (Notifications) and `GeofenceServiceCollectionExtensions` (Locations) shipped in the global namespace by mistake. A global type beats one imported by `using`, so in a MAUI app an unqualified `BatteryState` resolved to Shiny's enum instead of `Microsoft.Maui.Devices.BatteryState`. From 5.7.2 they are back in `Shiny.Power`, `Shiny.Notifications` and `Shiny` — always write the namespace import or FQN, never rely on the global resolution.

## Best Practices

- **Initialize Shiny early** -- `UseShiny()` must be called in the builder chain before building the MAUI app. For native apps, the host must be created and `Run()` called in the application startup.
- **Prefer attribute-based registration** -- tag services with `[Singleton]`/`[Scoped]`/`[Transient]` and let the `Shiny.Extensions.DependencyInjection` source generator emit `AddGeneratedServices()`. AOT-clean, no reflection at startup, multiple interfaces handled.
- **Prefer `[Bind]` partial properties** for persisted settings instead of `INotifyPropertyChanged` plumbing. The generator emits getters/setters that round-trip through the configured `IKeyValueStore`.
- **Keep startup tasks lightweight** -- `IShinyStartupTask.Start()` runs synchronously on the main thread at startup.
- **Use the right keyed store** -- `StoreKeys.Default` for general preferences (backed by SharedPreferences / NSUserDefaults / ApplicationData.LocalSettings / localStorage), `StoreKeys.Secure` for sensitive data (Android Keystore / iOS Keychain / Windows secure storage).
- **Use the static `Shiny.Stores.Default` / `Shiny.Stores.Secure` / `Shiny.Stores.Keyed(alias)` accessor** for one-off reads/writes outside DI.
- **Third-party containers and keyed services** -- Prism/DryIoc and other adapters that predate .NET 8 keyed services silently ignore `[FromKeyedServices]` and resolve the plain service type instead. `AddShinyStores()` registers the default `IKeyValueStore` unkeyed as well, so Shiny's own platform types still build on those containers. In *your* code, use the static `Shiny.Stores.Secure` / `Shiny.Stores.Keyed(...)` accessor rather than `[FromKeyedServices]` for non-default stores when the app uses a non-Microsoft container — a container that drops the key will inject the wrong store (or fail with `UnableToFindCtorWithAllResolvableArgs`).
- **Check `Host.IsInitialized`** before accessing `Host.Current` in code that may run before initialization.
- **Use `BindingList<T>`** for thread-safe observable collections that can be bound to UI.
- **Use the JSON contexts emitted by Shiny modules** if you mix `Shiny.Extensions.Serialization` with your own — Shiny.Jobs, Shiny.Gps, Shiny.Geofencing, Shiny.Notifications, and Shiny.Net.Http each ship their own `JsonSerializerContext` for AOT safety.

## Reference Files

- [API Reference](reference/api-reference.md)
- Public docs: https://shinylib.net/client/core/ (platform, lifecycle hooks, startup tasks, device monitoring, access & permissions, utilities, release notes)
