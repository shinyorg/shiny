# Shiny Core API Reference

## Installation

```xml
<!-- Core (required by all Shiny modules) -->
<PackageReference Include="Shiny.Core" />

<!-- MAUI hosting integration -->
<PackageReference Include="Shiny.Hosting.Maui" />

<!-- Native hosting base classes (non-MAUI) -->
<PackageReference Include="Shiny.Hosting.Native" />

<!-- Device monitoring (connectivity + battery) -->
<PackageReference Include="Shiny.Support.DeviceMonitoring" />

<!-- File-based entity repository -->
<PackageReference Include="Shiny.Support.Repositories" />

<!-- Remote configuration + platform preferences -->
<PackageReference Include="Shiny.Extensions.Configuration" />
```

Dependencies: `Microsoft.Extensions.DependencyInjection`, `Microsoft.Extensions.Logging`

## Namespaces

- `Shiny` -- Core types, enums, extension methods, platform types
- `Shiny.Hosting` -- `IHost`, `Host`, lifecycle interfaces
- `Shiny.Stores` -- Key-value stores, serializer, object store binder
- `Shiny.Stores.Impl` -- Default implementations (memory store, default serializer)
- `Shiny.Collections` -- Observable collection types
- `Shiny.Reflection` -- Reflection extension helpers
- `Shiny.Net` -- Connectivity types
- `Shiny.Power` -- Battery types
- `Shiny.Extensions.Stores.Repositories` -- Repository types
- `Shiny.Extensions.Configuration` -- Remote configuration types

---

## Hosting

### IHost

```csharp
namespace Shiny.Hosting;

public interface IHost : IDisposable
{
    IServiceProvider Services { get; }
    ILoggerFactory Logging { get; }
    void Run();
}
```

### Host (Static Access)

```csharp
namespace Shiny.Hosting;

public class Host : IHost
{
    public static IHost Current { get; }
    public static bool IsInitialized { get; }
    public static IServiceProvider ServiceProvider { get; }
    public static ILoggerFactory LoggingFactory { get; }
    public static T? GetService<T>();

    // Android-only
    public static AndroidPlatform Platform { get; }
    public static AndroidLifecycleExecutor Lifecycle { get; }

    // iOS/Mac Catalyst-only
    public static IosPlatform Platform { get; }
    public static IosLifecycleExecutor Lifecycle { get; }
}
```

### HostBuilder

```csharp
namespace Shiny;

public class HostBuilder
{
    public static HostBuilder Create(
        IServiceCollection? services = null,
        ILoggingBuilder? loggingBuilder = null
    );

    public IServiceCollection Services { get; }
    public ILoggingBuilder Logging { get; }
    public Func<IServiceCollection, IServiceProvider>? ConfigureContainer { get; set; }
    public IHost Build();
}
```

### MAUI Extension (Shiny.Hosting.Maui)

```csharp
namespace Shiny;

public static class ShinyExtensions
{
    public static MauiAppBuilder UseShiny(this MauiAppBuilder builder);
}
```

### Native Hosting Base Classes (Shiny.Hosting.Native)

```csharp
namespace Shiny;

// iOS
public abstract class ShinyAppDelegate : UIApplicationDelegate
{
    protected abstract IHost CreateShinyHost();
}

// Android Application
public abstract class ShinyAndroidApplication : Application
{
    protected abstract IHost CreateShinyHost();
}

// Android Activity
public abstract class ShinyAndroidActivity : AppCompatActivity { }
```

---

## Startup and Lifecycle

### IShinyStartupTask

```csharp
namespace Shiny;

public interface IShinyStartupTask
{
    void Start();
}
```

### IShinyComponentStartup

```csharp
namespace Shiny;

public interface IShinyComponentStartup
{
    void ComponentStart();
}
```

### ShinyLifecycleTask

```csharp
namespace Shiny;

// On Android: implements IAndroidLifecycle.IApplicationLifecycle, IShinyStartupTask
// On iOS:     implements IIosLifecycle.IApplicationLifecycle, IShinyStartupTask
public partial class ShinyLifecycleTask
{
    public bool? IsInForeground { get; }
    public virtual void Start();
    protected virtual void OnStateChanged(bool backgrounding);
    public void OnBackground();
    public virtual void OnForeground();
}
```

---

## Enums

### AccessState

```csharp
namespace Shiny;

public enum AccessState
{
    Unknown,
    NotSupported,
    NotSetup,
    Disabled,
    Restricted,
    Denied,
    Available
}
```

### ActivityState (Android)

```csharp
namespace Shiny;

public enum ActivityState
{
    Created,
    Resumed,
    Paused,
    Destroyed,
    SaveInstanceState,
    Started,
    Stopped
}
```

---

## Records

### ActivityChanged (Android)

```csharp
namespace Shiny;

public record ActivityChanged(
    Activity Activity,
    ActivityState State,
    Bundle? StateBundle
);
```

### PermissionRequestResult (Android)

```csharp
namespace Shiny;

public record PermissionRequestResult(
    int RequestCode,
    string[] Permissions,
    Permission[] GrantResults
)
{
    public bool IsSuccess();
    public int Length { get; }
    public (string, Permission) this[int index] { get; }
    public bool IsGranted(string permission);
}
```

### AndroidPermission (Android)

```csharp
namespace Shiny;

public record AndroidPermission(
    string Permission,
    int? MinSdkVersion,
    int? MaxSdkVersion
);
```

---

## Exceptions

### PermissionException

```csharp
namespace Shiny;

public class PermissionException : Exception
{
    public PermissionException(string module, AccessState badStatus);
}
```

---

## Platform Abstractions

### IPlatform

```csharp
namespace Shiny;

public interface IPlatform
{
    void InvokeOnMainThread(Action action);
    DirectoryInfo AppData { get; }
    DirectoryInfo Cache { get; }
    DirectoryInfo Public { get; }
}
```

### AndroidPlatform (Android)

Extends `IPlatform` with Android-specific functionality:

```csharp
namespace Shiny;

public partial class AndroidPlatform : IPlatform
{
    public Application AppContext { get; }
    public Activity? CurrentActivity { get; }
    public event EventHandler<ActivityChanged> ActivityChanged;
    public Task<ActivityChanged> WaitForActivity(ActivityState state = ActivityState.Resumed, CancellationToken cancellationToken = default);

    // Permissions
    public AccessState GetCurrentPermissionStatus(string androidPermission);
    public Task<AccessState> RequestAccess(string androidPermission);
    public Task<PermissionRequestResult> RequestPermissions(params string[] androidPermissions);
    public Task<PermissionRequestResult> RequestPermissions(CancellationToken cancellationToken, params string[] androidPermissions);
    public Task<PermissionRequestResult> RequestFilteredPermissions(params AndroidPermission[] androidPermissions);
    public Task<AccessState> RequestForegroundServicePermissions();
    public bool IsInManifest(string androidPermission);
    public bool EnsureAllManifestEntries(params AndroidPermission[] androidPermissions);

    // Services
    public void StartService(Type serviceType, bool stopWithTask = true);
    public void StopService(Type serviceType);

    // Resources
    public int GetDrawableByName(string name);
    public int GetNotificationIconResource();
    public int GetColorByName(string colorName);
    public int GetResourceIdByName(string iconName);
    public int GetRawResourceIdByName(string rawName);

    // Utilities
    public T GetSystemService<T>(string key) where T : Java.Lang.Object;
    public Intent CreateIntent<T>(params string[] actions);
    public PendingIntent GetBroadcastPendingIntent<T>(...);
    public PendingIntentFlags GetPendingIntentFlags(PendingIntentFlags flags);
    public void RegisterBroadcastReceiver<T>(bool exported, params string[] actions) where T : BroadcastReceiver, new();
    public T GetIntentValue<T>(string intentAction, Func<Intent, T> transform);
}
```

### IosPlatform (iOS/Mac Catalyst)

```csharp
namespace Shiny;

public class IosPlatform : IPlatform
{
    public DirectoryInfo AppData { get; }
    public DirectoryInfo Cache { get; }
    public DirectoryInfo Public { get; }
    public string? ApplicationIdentifier { get; }
    public void InvokeOnMainThread(Action action);
}
```

---

## Android Lifecycle Interfaces

```csharp
namespace Shiny.Hosting;

public interface IAndroidLifecycle
{
    // ProcessLifecycleOwner ON_START / ON_STOP: foreground when an activity becomes visible, background once none is
    // visible - not while a permission dialog or split screen only covers the app
    public interface IApplicationLifecycle
    {
        void OnForeground();
        void OnBackground();
    }

    public interface IOnActivityOnCreate
    {
        void ActivityOnCreate(Activity activity, Bundle? savedInstanceState);
    }

    public interface IOnActivityRequestPermissionsResult
    {
        void Handle(Activity activity, int requestCode, string[] permissions, Permission[] grantResults);
    }

    public interface IOnActivityNewIntent
    {
        void Handle(Activity activity, Intent intent);
    }

    public interface IOnActivityResult
    {
        void Handle(Activity activity, int requestCode, Result resultCode, Intent data);
    }
}
```

---

## iOS Lifecycle Interfaces

```csharp
namespace Shiny.Hosting;

public interface IIosLifecycle
{
    public interface IApplicationLifecycle
    {
        void OnForeground();
        void OnBackground();
    }

    public interface IOnFinishedLaunching
    {
        void Handle(UIApplicationLaunchEventArgs args);
    }

    public interface IRemoteNotifications
    {
        void OnRegistered(NSData deviceToken);
        void OnFailedToRegister(NSError error);
        void OnDidReceive(NSDictionary userInfo, Action<UIBackgroundFetchResult> completionHandler);
    }

    public interface INotificationHandler
    {
        void OnDidReceiveNotificationResponse(UNNotificationResponse response, Action completionHandler);
        void OnWillPresentNotification(UNNotification notification, Action<UNNotificationPresentationOptions> completionHandler);
    }

    public interface IHandleEventsForBackgroundUrl
    {
        bool Handle(string sessionIdentifier, Action completionHandler);
    }

    public interface IContinueActivity
    {
        bool Handle(NSUserActivity activity, UIApplicationRestorationHandler completionHandler);
    }
}
```

---

## Key-Value Stores

### IKeyValueStore

```csharp
namespace Shiny.Stores;

public interface IKeyValueStore
{
    string Alias { get; }
    bool IsReadOnly { get; }
    bool Remove(string key);
    void Clear();
    bool Contains(string key);
    object? Get(Type type, string key);
    void Set(string key, object value);
}
```

Built-in store aliases:
- `"settings"` -- Platform preferences (SharedPreferences on Android, NSUserDefaults on iOS)
- `"secure"` -- Secure storage (Android Keystore, iOS Keychain)
- `"memory"` -- In-memory store (not persisted)

### IKeyValueStoreFactory

```csharp
namespace Shiny.Stores;

public interface IKeyValueStoreFactory
{
    string[] AvailableStores { get; }
    bool HasStore(string aliasName);
    IKeyValueStore GetStore(string aliasName);
    IKeyValueStore DefaultStore { get; }
    void SetDefaultStore(string aliasName);
}
```

### ISerializer

```csharp
namespace Shiny.Stores;

public interface ISerializer
{
    T Deserialize<T>(string value);
    object Deserialize(Type objectType, string value);
    string Serialize(object value);
}
```

Default implementation uses `System.Text.Json`.

### IObjectStoreBinder

```csharp
namespace Shiny.Stores;

public interface IObjectStoreBinder
{
    void Bind(INotifyPropertyChanged npc, string? keyValueStoreAlias = null);
    void Bind(INotifyPropertyChanged npc, IKeyValueStore store);
    void UnBind(INotifyPropertyChanged npc);
    void UnBindAll();
}
```

### ObjectStoreBinderAttribute

```csharp
namespace Shiny.Stores;

[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public class ObjectStoreBinderAttribute : Attribute
{
    public ObjectStoreBinderAttribute(string storeAlias);
    public string StoreAlias { get; }
}
```

---

## Store Extension Methods

```csharp
namespace Shiny;

public static class StoreExtensions
{
    // Type-safe get with default value
    public static T Get<T>(this IKeyValueStore store, string key, T defaultValue = default);

    // Get that throws if key is missing
    public static T GetRequired<T>(this IKeyValueStore store, string key);

    // Set value or remove if null/default
    public static void SetOrRemove(this IKeyValueStore store, string key, object? value);

    // Thread-safe integer incrementor
    public static int IncrementValue(this IKeyValueStore store, string key = "NextId");

    // Set only if key does not already exist
    public static bool SetDefault<T>(this IKeyValueStore store, string key, T value);

    // Check if object is null or default for its type
    public static bool IsNullOrDefault(this object? obj);
}
```

---

## Collections

### INotifyReadOnlyCollection\<T\>

```csharp
namespace Shiny;

public interface INotifyReadOnlyCollection<T> : INotifyCollectionChanged, IReadOnlyList<T> { }
```

### INotifyCollectionChanged\<T\>

```csharp
namespace Shiny.Collections;

public interface INotifyCollectionChanged<T> : INotifyCollectionChanged, IList<T>, INotifyReadOnlyCollection<T>
{
    void AddRange(params IEnumerable<T> items);
    void RemoveRange(params IEnumerable<T> items);
    void ReplaceAll(params IEnumerable<T> items);
}
```

### BindingList\<T\>

Thread-safe `ObservableCollection<T>` implementing `INotifyCollectionChanged<T>`:

```csharp
namespace Shiny.Collections;

public class BindingList<T> : ObservableCollection<T>, INotifyCollectionChanged<T>
{
    public void AddRange(params IEnumerable<T> items);
    public void RemoveRange(params IEnumerable<T> items);
    public void ReplaceAll(params IEnumerable<T> newItems);
}
```

---

## Base Classes

### NotifyPropertyChanged

```csharp
namespace Shiny;

public class NotifyPropertyChanged : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool HasSubscribers { get; }
    protected virtual void OnNpcHookChanged(bool hasSubscribers);
    protected virtual void RaisePropertyChanged([CallerMemberName] string? propertyName = null);
    protected virtual void RaisePropertyChanged<T>(Expression<Func<T>> expression);
    protected virtual bool Set<T>(ref T property, T value, [CallerMemberName] string? propertyName = null);
}
```

---

## General Extension Methods

```csharp
namespace Shiny;

public static class GeneralExtensions
{
    // Conditional Where filter (skips if expression is null)
    public static IEnumerable<T> WhereIf<T>(
        this IEnumerable<T> en, Expression<Func<T, bool>>? expression
    );

    // String.IsNullOrWhiteSpace shorthand
    public static bool IsEmpty(this string? s);

    // Assert AccessState is Available (throws if not)
    public static void Assert(
        this AccessState state, string? message = null, bool allowRestricted = false
    );
}
```

---

## Service Provider Extension Methods

```csharp
namespace Shiny;

public static class ServiceProviderExtensions
{
    // Check if a service type is registered
    public static bool HasService<TService>(this IServiceCollection services);
    public static bool HasService(this IServiceCollection services, Type serviceType);

    // Check if an implementation type is registered
    public static bool HasImplementation<TImpl>(this IServiceCollection services);
    public static bool HasImplementation(this IServiceCollection services, Type implementationType);

    // Lazy service resolution
    public static Lazy<T> GetLazyService<T>(this IServiceProvider services, bool required = false);

    // Register implementation for all its interfaces with auto-binding
    public static IServiceCollection AddShinyService<TImpl>(this IServiceCollection services) where TImpl : class;
    public static IServiceCollection AddShinyService(this IServiceCollection services, Type implementationType);

    // Run async delegates on all registered services of a type
    public static Task RunDelegates<T>(this IServiceProvider services, Func<T, Task> execute, ILogger logger);
    public static Task RunDelegates<T>(this IEnumerable<T> services, Func<T, Task> execute, ILogger logger);
}
```

---

## Platform Extension Methods

```csharp
namespace Shiny;

public static class PlatformExtensions
{
    // Invoke async Task on main thread
    public static Task<T> InvokeTaskOnMainThread<T>(
        this IPlatform platform, Func<Task<T>> func, CancellationToken cancelToken = default
    );
    public static Task InvokeTaskOnMainThread(
        this IPlatform platform, Func<Task> func, CancellationToken cancelToken = default
    );

    // Invoke sync function on main thread, return Task
    public static Task<T> InvokeOnMainThreadAsync<T>(
        this IPlatform platform, Func<T> func, CancellationToken cancelToken = default
    );
    public static Task InvokeOnMainThreadAsync(
        this IPlatform platform, Action action, CancellationToken cancelToken = default
    );

    // Extract embedded resource to file
    public static string ResourceToFilePath(
        this IPlatform platform, Assembly assembly, string resourceName
    );
}
```

---

## Device Monitoring (Shiny.Support.DeviceMonitoring)

### IConnectivity

```csharp
namespace Shiny.Net;

public interface IConnectivity
{
    // Fires when connectivity state changes; read ConnectionTypes / Access in the handler
    event EventHandler? Changed;
    ConnectionTypes ConnectionTypes { get; }
    NetworkAccess Access { get; }

    // Costs money / data allowance: Android !NOT_METERED, Apple NWPath.IsExpensive, Windows ConnectionCost
    // (fixed/variable/roaming/over limit), browser saveData or cellular, Linux a WWAN interface. False when offline.
    // Separate from NetworkAccess.ConstrainedInternet (Low Data Mode / roaming). Default interface member:
    // an older implementation without it treats cellular as metered.
    bool IsMetered => this.ConnectionTypes.HasFlag(ConnectionTypes.Cellular);
}
```

### ConnectionTypes (Flags)

```csharp
namespace Shiny.Net;

[Flags]
public enum ConnectionTypes
{
    None = 0,
    Unknown = 1,
    Bluetooth = 2,
    Wired = 4,
    Wifi = 8,
    Cellular = 16
}
```

### NetworkAccess

```csharp
namespace Shiny.Net;

public enum NetworkAccess
{
    Unknown,
    None,
    Local,
    ConstrainedInternet,
    Internet
}
```

### InternetAccess

```csharp
namespace Shiny.Net;

public enum InternetAccess
{
    None = 0,
    Any = 1,        // any internet, constrained or metered included
    Unmetered = 2   // not constrained and not IsMetered
}
```

### Connectivity Extension Methods

```csharp
namespace Shiny;

public static class ConnectivityExtensions
{
    public static bool IsInternetAvailable(this IConnectivity connectivity, bool allowConstrained = true);
    public static bool IsInternetAvailable(this IConnectivity connectivity, InternetAccess access);
    public static bool IsUnmeteredInternetAvailable(this IConnectivity connectivity); // !constrained && !IsMetered
}
```

### IBattery

```csharp
namespace Shiny.Power;

public interface IBattery
{
    // Fires when the status, level, power source or energy saver changes; read the properties in the handler
    event EventHandler? Changed;
    BatteryState Status { get; }
    double Level { get; }
    BatteryPowerSource PowerSource { get; }       // external power reads AC except on Android and Linux
    EnergySaverStatus EnergySaverStatus { get; }  // Low Power Mode / Battery Saver / Energy Saver / power-saver profile
}
```

### BatteryState

```csharp
namespace Shiny.Power;

public enum BatteryState
{
    Unknown,
    None,
    Charging,
    Full,
    NotCharging,
    Discharging
}

public enum BatteryPowerSource
{
    Unknown,
    Battery,
    AC,
    Usb,
    Wireless
}

public enum EnergySaverStatus
{
    Unknown,
    On,
    Off
}
```

### IThermalMonitor

```csharp
namespace Shiny.Power;

// services.AddThermalMonitor() - registered on every platform; Unknown where unsupported
public interface IThermalMonitor
{
    event EventHandler? Changed;   // platform listener runs only while subscribed
    ThermalState State { get; }
}

public enum ThermalState
{
    Unknown,   // Windows, Linux, browser, plain .NET, Android < 29
    Nominal,   // Android NONE
    Fair,      // Android LIGHT
    Serious,   // Android MODERATE / SEVERE
    Critical   // Android CRITICAL / EMERGENCY / SHUTDOWN
}
```

### Thermal Extension Methods

```csharp
namespace Shiny;

public static class ThermalMonitorExtensions
{
    public static bool IsThrottled(this IThermalMonitor monitor);  // Serious or Critical
    public static bool IsThrottled(this ThermalState state);
}
```

### Battery Extension Methods

```csharp
namespace Shiny;

public static class BatteryExtensions
{
    // Charging, Full, None (no battery) and NotCharging (on external power but holding, e.g. a charge limit)
    public static bool IsPluggedIn(this IBattery battery);
}
```

### Registration

```csharp
namespace Shiny;

public static class DeviceMonitoringExtensions
{
    public static IServiceCollection AddConnectivity(this IServiceCollection services);
    public static IServiceCollection AddBattery(this IServiceCollection services);
    public static IServiceCollection AddThermalMonitor(this IServiceCollection services);
}
```

---

## Repository (Shiny.Support.Repositories)

### IRepositoryEntity

```csharp
namespace Shiny.Extensions.Stores.Repositories;

public interface IRepositoryEntity
{
    string Identifier { get; }
}
```

### IRepository

```csharp
namespace Shiny.Extensions.Stores.Repositories;

public interface IRepository
{
    // Fires on every mutation; inspect e.Action, e.EntityType, e.Entity in the handler
    event EventHandler<(RepositoryAction Action, Type EntityType, IRepositoryEntity? Entity)>? ActionOccurred;

    bool Exists<T>(string identifier) where T : IRepositoryEntity;
    T? Get<T>(string identifier) where T : IRepositoryEntity;
    IReadOnlyList<T> GetAll<T>() where T : IRepositoryEntity;
    bool Set<T>(T entity) where T : IRepositoryEntity;
    bool Remove<T>(string identifier) where T : IRepositoryEntity;
    void Clear<T>() where T : IRepositoryEntity;
    void Insert<T>(T entity) where T : IRepositoryEntity;
    void Update<T>(T entity) where T : IRepositoryEntity;
}
```

### RepositoryAction

```csharp
namespace Shiny.Extensions.Stores.Repositories;

public enum RepositoryAction
{
    Remove,
    Add,
    Update,
    Clear
}
```

### RepositoryException

```csharp
namespace Shiny.Extensions.Stores.Repositories;

public class RepositoryException : Exception
{
    public RepositoryException(string message);
}
```

### Repository Extension Methods

```csharp
namespace Shiny;

public static class RepositoryExtensions
{
    // Register default file-system backed repository (platform-only)
    public static IServiceCollection AddDefaultRepository(this IServiceCollection services);

    // Remove by entity instance
    public static bool Remove<T>(this IRepository repository, T item) where T : IRepositoryEntity;
}
```

---

## Remote Configuration (Shiny.Extensions.Configuration)

### IRemoteConfigurationProvider

```csharp
namespace Shiny.Extensions.Configuration;

public interface IRemoteConfigurationProvider : IConfigurationProvider
{
    DateTimeOffset? LastLoaded { get; }
    Task LoadAsync(CancellationToken cancellationToken = default);
}
```

### RemoteConfig

```csharp
namespace Shiny.Extensions.Configuration;

public record RemoteConfig(
    string Uri,
    IConfiguration CurrentConfiguration,
    bool WaitForLoadOnStartup = false,
    string ConfigurationFilePath = "remotesettings.json"
);
```

### Configuration Builder Extensions

```csharp
namespace Microsoft.Extensions.Configuration;

public static partial class ConfigurationBuilderExtensions
{
    // Add JSON from platform bundle (iOS bundle / Android assets)
    public static IConfigurationBuilder AddJsonPlatformBundle(
        this IConfigurationBuilder builder,
        string? environment = null,
        bool optional = true,
        bool addPlatformSpecific = true
    );

    // Add platform-specific preferences (NSUserDefaults / SharedPreferences)
    public static IConfigurationBuilder AddPlatformPreferences(this IConfigurationBuilder builder);

    // Add remote configuration (iOS/Android shorthand - cached in LocalApplicationData, loads in the background)
    public static IConfigurationBuilder AddRemote(
        this IConfigurationBuilder builder,
        string configurationUri,
        string configurationFileName = "remotesettings.json",
        Func<RemoteConfig, CancellationToken, Task<JsonNode>>? getData = null
    );

    // Add remote configuration with an explicit cache file (all platforms). Note: URI first.
    // waitForRemoteLoad blocks the configuration build on the first fetch, but a failed fetch (offline first
    // launch, server down) is logged and never fails the build - the cached file keeps serving.
    // Await GetRemoteConfigurationProvider().LoadAsync() yourself when you need the error.
    // The remote provider serves the cached/fetched values itself, so with waitForRemoteLoad they are readable as
    // soon as Build() returns, and each later load raises the configuration's reload token.
    // RemoteConfig.CurrentConfiguration (for getData) is the configuration added before this call (the
    // ConfigurationManager itself under MAUI / the generic host) with the last remote payload - the cache file or the
    // previous load - on top, so getData can send a cached ETag/token. Built only when getData reads it.
    // Replaces AddRemote(configurationFilePath, configurationUri, ...), which was ambiguous on iOS/Android;
    // that overload is gone there and [Obsolete] elsewhere - never generate it.
    public static IConfigurationBuilder AddRemoteWithCacheFile(
        this IConfigurationBuilder builder,
        string configurationUri,
        string configurationFilePath,
        Func<RemoteConfig, CancellationToken, Task<JsonNode>>? getData = null,
        bool waitForRemoteLoad = true
    );

    // Get the remote provider from a built configuration
    public static IRemoteConfigurationProvider GetRemoteConfigurationProvider(
        this IConfigurationRoot configuration
    );
}
```

---

## Utility Types

### IAndroidForegroundServiceDelegate (Android)

```csharp
namespace Shiny;

public interface IAndroidForegroundServiceDelegate
{
    void Configure(NotificationCompat.Builder builder);
}
```

### AndroidPermissions Constants (Android)

```csharp
namespace Shiny;

public static class AndroidPermissions
{
    public const string ForegroundServiceLocation = "android.permission.FOREGROUND_SERVICE_LOCATION";
}
```

---

## Usage Examples

### Persisting Settings with INotifyPropertyChanged

```csharp
using Shiny;
using Shiny.Stores;

[ObjectStoreBinder("settings")]
public class AppSettings : NotifyPropertyChanged
{
    string _userName = string.Empty;
    public string UserName
    {
        get => this._userName;
        set => this.Set(ref this._userName, value);
    }

    bool _isDarkMode;
    public bool IsDarkMode
    {
        get => this._isDarkMode;
        set => this.Set(ref this._isDarkMode, value);
    }
}

// Registration in MauiProgram.cs:
builder.Services.AddShinyService<AppSettings>();

// Usage via DI:
public class MyViewModel
{
    public MyViewModel(AppSettings settings)
    {
        // Properties are automatically loaded from "settings" store
        var name = settings.UserName;

        // Setting a property automatically persists it
        settings.UserName = "Allan";
    }
}
```

### Implementing a Startup Task

```csharp
using Shiny;

public class AppInitTask : IShinyStartupTask
{
    readonly ILogger<AppInitTask> _logger;

    public AppInitTask(ILogger<AppInitTask> logger)
    {
        _logger = logger;
    }

    public void Start()
    {
        _logger.LogInformation("App initialized");
    }
}

// Registration:
builder.Services.AddSingleton<IShinyStartupTask, AppInitTask>();
```

### Using ShinyLifecycleTask for Foreground/Background

```csharp
using Shiny;

public class MyLifecycleTask : ShinyLifecycleTask
{
    readonly ILogger<MyLifecycleTask> _logger;

    public MyLifecycleTask(ILogger<MyLifecycleTask> logger)
    {
        _logger = logger;
    }

    public override void Start()
    {
        _logger.LogInformation("Lifecycle task started");
    }

    protected override void OnStateChanged(bool backgrounding)
    {
        if (backgrounding)
            _logger.LogInformation("App went to background");
        else
            _logger.LogInformation("App came to foreground");
    }
}

// Registration:
builder.Services.AddShinyService<MyLifecycleTask>();
```

### Using IKeyValueStore Directly

```csharp
using Shiny.Stores;

public class CacheService
{
    readonly IKeyValueStore _store;

    public CacheService(IKeyValueStoreFactory factory)
    {
        _store = factory.GetStore("settings");
    }

    public void SaveToken(string token) => _store.Set("auth_token", token);
    public string? GetToken() => _store.Get<string>("auth_token");
    public void ClearToken() => _store.Remove("auth_token");

    public int GetNextId() => _store.IncrementValue("LastId");
}
```

### Monitoring Connectivity

```csharp
using Shiny;
using Shiny.Net;

public class NetworkAwareService : IDisposable
{
    readonly IConnectivity _connectivity;

    public NetworkAwareService(IConnectivity connectivity)
    {
        _connectivity = connectivity;
        _connectivity.Changed += this.OnConnectivityChanged;
    }

    void OnConnectivityChanged(object? sender, EventArgs args)
    {
        // Read the current state from the connectivity instance in the handler
        if (_connectivity.IsInternetAvailable())
            Console.WriteLine("Internet available");
        else
            Console.WriteLine("No internet");
    }

    public void Dispose() => _connectivity.Changed -= this.OnConnectivityChanged;
}
```

### Using the Repository

```csharp
using System.Linq;
using Shiny.Extensions.Stores.Repositories;

public record TodoItem : IRepositoryEntity
{
    public string Identifier { get; init; } = Guid.NewGuid().ToString();
    public string Title { get; init; } = string.Empty;
    public bool IsComplete { get; init; }
}

public class TodoService : IDisposable
{
    readonly IRepository _repository;

    public TodoService(IRepository repository)
    {
        _repository = repository;

        // React to any change to the store
        _repository.ActionOccurred += this.OnRepositoryChanged;
    }

    void OnRepositoryChanged(object? sender, (RepositoryAction Action, Type EntityType, IRepositoryEntity? Entity) e)
    {
        if (e.EntityType == typeof(TodoItem))
            Console.WriteLine($"TodoItem {e.Action}: current count = {_repository.GetAll<TodoItem>().Count}");
    }

    public void AddItem(TodoItem item) => _repository.Insert(item);
    public IReadOnlyList<TodoItem> GetPending() => _repository.GetAll<TodoItem>().Where(x => !x.IsComplete).ToList();
    public void Complete(string id)
    {
        var item = _repository.Get<TodoItem>(id);
        if (item != null)
            _repository.Set(item with { IsComplete = true });
    }

    public void Dispose() => _repository.ActionOccurred -= this.OnRepositoryChanged;
}
```

### Property Change Monitoring

```csharp
using System.ComponentModel;
using Shiny;

public class SettingsWatcher : IDisposable
{
    readonly AppSettings _settings;

    public SettingsWatcher(AppSettings settings)
    {
        _settings = settings;
        _settings.PropertyChanged += this.OnSettingsChanged;
    }

    void OnSettingsChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(AppSettings.IsDarkMode))
            Console.WriteLine($"Dark mode: {_settings.IsDarkMode}");
    }

    public void Dispose() => _settings.PropertyChanged -= this.OnSettingsChanged;
}
```

### Android Lifecycle Hook

```csharp
using Shiny.Hosting;
using Android.App;
using Android.Content;

public class DeepLinkHandler : IAndroidLifecycle.IOnActivityNewIntent
{
    public void Handle(Activity activity, Intent intent)
    {
        var data = intent?.DataString;
        if (data != null)
            Console.WriteLine($"Deep link received: {data}");
    }
}

// Registration:
builder.Services.AddSingleton<IAndroidLifecycle.IOnActivityNewIntent, DeepLinkHandler>();
```

### iOS Lifecycle Hook

```csharp
using Shiny.Hosting;
using Foundation;
using UIKit;

public class UniversalLinkHandler : IIosLifecycle.IContinueActivity
{
    public bool Handle(NSUserActivity activity, UIApplicationRestorationHandler completionHandler)
    {
        if (activity.ActivityType == NSUserActivityType.BrowsingWeb)
        {
            var url = activity.WebPageUrl?.ToString();
            Console.WriteLine($"Universal link: {url}");
            return true;
        }
        return false;
    }
}

// Registration:
builder.Services.AddSingleton<IIosLifecycle.IContinueActivity, UniversalLinkHandler>();
```

---

## Troubleshooting

| Issue | Solution |
|-------|----------|
| `InvalidOperationException: ServiceProvider is not initialized` | Ensure `UseShiny()` is called in MAUI setup, or `host.Run()` is called in native app startup before accessing `Host.Current`. |
| Properties not persisting on `NotifyPropertyChanged` objects | Use `AddShinyService<T>()` for registration, not `AddSingleton<T>()`. The auto-binding only works with `AddShinyService`. |
| `ArgumentException: No key/value store named X` | Verify the store alias matches a registered `IKeyValueStore`. Built-in aliases are `"settings"`, `"secure"`. |
| Android permissions always returning `Denied` | Ensure permissions are declared in `AndroidManifest.xml`. Use `IsInManifest()` to verify at runtime. |
| `TimeoutException` on Android permission request | A current activity must be available. Ensure `ShinyAndroidActivity` is used or `Host.Lifecycle.OnActivityOnCreate` is called. |
| iOS lifecycle hooks not firing | Ensure you inherit `ShinyAppDelegate` or call `UseShiny()` in MAUI. The `IosLifecycleExecutor` dispatches events to registered handlers. |
| `RepositoryException` on Insert | The entity `Identifier` already exists. Use `Set` for upsert behavior, or check `Exists` first. |
| Remote configuration not loading | Check that `AddRemote()` is called on the `IConfigurationBuilder` and the URI is accessible. Use `GetRemoteConfigurationProvider()` to force a reload with `LoadAsync()`. |
| `ObjectStoreBinder` skipping properties | Only properties with both public get and set accessors are bound. Ensure properties are not read-only. |
