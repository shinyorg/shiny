---
name: shiny-locations-push
description: Location query push with Shiny.Locations.Push - a server asks "where is this device right now?" with a push and the device answers with its location and no UI. Native iOS location push (a CLLocationPushServiceExtension built during dotnet build, no Xcode project) and a high-priority FCM data message on Android, with one reply contract for the server.
auto_invoke: true
triggers:
  - location push
  - location query
  - location query push
  - find my device
  - where is device
  - where is my device
  - locate device remotely
  - ask device for location
  - CLLocationPushServiceExtension
  - startMonitoringLocationPushes
  - StartMonitoringLocationPushes
  - com.apple.developer.location.push
  - com.apple.location.push.service
  - apns-push-type location
  - location-query
  - Shiny.Locations.Push
  - ILocationPushManager
  - ILocationPushDelegate
  - LocationPushDelegate
  - AddLocationPush
  - LocationPushConfig
  - LocationPushRegistration
  - LocationPushCapabilities
  - LocationQuery
  - LocationQueryRecord
  - LocationQueryOutcome
  - LocationQueryAccuracy
  - LocationFix
  - GetRecentQueries
  - UpdateReplyHeaders
  - shinyLocationQueryId
  - shinyLocationQueryReplyUri
  - ShinyLocationPushExtension
  - ShinyLocationPushAppGroup
  - ShinyLocationPushExtensionBundleId
  - ShinyLocationPushExtensionSource
---

# Shiny Location Push

`Shiny.Locations.Push` lets a server ask a device for its current location with a push. The device gets one fix and
POSTs it to the reply URL that came in the push - no UI, no app open. The same declarative reply contract is used on
every platform, so the server doesn't care which platform answers.

## When to Use This Skill

- "Find my device", family/friend location sharing where the *other* person asks, fleet "where is unit 12 right now?"
- The user mentions `CLLocationPushServiceExtension`, `startMonitoringLocationPushes`, `apns-push-type: location` or
  the `com.apple.developer.location.push` entitlement.

Continuous tracking is **not** this - use Shiny.Gps background listeners (`shiny-locations` skill).

## Read this first - the Apple entitlement

**iOS location push needs `com.apple.developer.location.push`, which Apple grants only on request and only for
approved use cases** (e.g. a user sharing location with people who can ask for it). Until the team's provisioning
profile carries it, `Register()` fails with "missing the com.apple.developer.location.push entitlement" and device
builds that include it fail to sign. Tell the user to request it on day one. It also needs `aps-environment` (Push
Notifications capability) and **Always** location authorization - with When-In-Use every query is answered `denied`.

## Platform support

| Platform | How | `Capabilities` |
|----------|-----|----------------|
| iOS 15+ | Native: APNs `apns-push-type: location` to topic `{bundleId}.location-query` wakes a Swift `CLLocationPushServiceExtension` (no C# runs), even if the app was never launched since reboot | `Native` |
| Android | Emulated: high-priority FCM **data** message with `shinyLocationQueryId`, claimed from Shiny.Push (`IPushMessageHandler`) before your push delegate | `PushEmulated` |
| Blazor WebAssembly | **Impossible** - a service worker has no Geolocation API. `Register` throws `PlatformNotSupportedException` | - |
| Mac Catalyst, macOS, Windows, Linux | Not supported in v1 - `Register` throws `PlatformNotSupportedException` | - |

## Packages and namespaces

| Item | Value |
|------|-------|
| NuGet | `Shiny.Locations.Push` (references `Shiny.Gps` and `Shiny.Push`) |
| Namespace | `Shiny.Locations` (types); `Shiny` (`AddLocationPush`) |

## Registration

```csharp
// MauiProgram - after AddGps / AddPush if you call them yourself (AddLocationPush adds them only when missing)
builder.Services.AddLocationPush<MyLocationPushDelegate>(new LocationPushConfig
{
    DesiredAccuracy = LocationQueryAccuracy.HundredMeters, // Best (default) / NearestTenMeters / HundredMeters / Kilometer
    Timeout = TimeSpan.FromSeconds(10),                    // default 10s - keep it short
    DefaultReplyUri = null                                 // normally the server sends a signed reply URL per push
});
```

## iOS project file (required on iOS)

```xml
<PropertyGroup Condition="$([MSBuild]::GetTargetPlatformIdentifier('$(TargetFramework)')) == 'ios'">
    <ShinyLocationPushExtension>true</ShinyLocationPushExtension>
    <ShinyLocationPushAppGroup>group.com.mycompany.myapp</ShinyLocationPushAppGroup>
</PropertyGroup>
<!-- location push also needs the Push Notifications capability -->
<ItemGroup Condition="$([MSBuild]::GetTargetPlatformIdentifier('$(TargetFramework)')) == 'ios'">
    <CustomEntitlements Include="aps-environment" Type="string" Value="development" />
</ItemGroup>
```

Info.plist needs **both** `NSLocationWhenInUseUsageDescription` and `NSLocationAlwaysAndWhenInUseUsageDescription`
(the build warns otherwise). The build compiles `PlugIns/ShinyLocationPush.appex`, adds the app group to both bundles
and `com.apple.developer.location.push` to the app, and signs the extension on device builds (it needs its own
provisioning profile with App Groups for `$(ApplicationId).LocationPush`).

| Property | Default | Purpose |
|----------|---------|---------|
| `ShinyLocationPushExtension` | false | Build the extension (iOS app projects, macOS build host only) |
| `ShinyLocationPushAppGroup` | required | App group shared by the app and the extension (config + answered-query queue) |
| `ShinyLocationPushExtensionBundleId` | `$(ApplicationId).LocationPush` | Extension bundle id |
| `ShinyLocationPushExtensionCodesignProvision` | best match | Extension provisioning profile |
| `ShinyLocationPushExtensionCodesignEntitlements` | generated | Custom extension entitlements (must list the app group) |
| `ShinyLocationPushAddAppEntitlements` | true | `false` when the app group and location push entitlement are already in Entitlements.plist |
| `ShinyLocationPushExtensionMinimumOSVersion` | `SupportedOSPlatformVersion` (min 15.0) | Extension deployment target |
| `ShinyLocationPushExtensionPrincipalClass` | `ShinyLocationPushService` | For your own Swift |
| Item `ShinyLocationPushExtensionSource` | - | Your own Swift replacing `ShinyLocationPushService.swift` (`ShinyLocationPushCore.swift` stays) |

## Android setup

- Shiny.Push must be registered with FCM (google-services.json). `Register()` calls `IPushManager.RequestAccess()` if
  it hasn't been - which asks for POST_NOTIFICATIONS on Android 13+, and Shiny.Push unregisters itself when the user
  turns notifications off (location push goes with it).
- `RequestAccess()` asks for fine/coarse and then `ACCESS_BACKGROUND_LOCATION`; declare them in the manifest. No
  foreground service is needed: FCM keeps the process for the claim (~19 s) and background location covers the fix.
- FCM may **deprioritize** high-priority messages that never produce a visible notification - tell the user; a server
  should not rely on Android answers being instant.
- Requires Google Play services (FCM does anyway).

## Using it

```csharp
public class LocationShareViewModel(ILocationPushManager locationPush, MyApi api)
{
    public async Task Enable()
    {
        var access = await locationPush.RequestAccess();   // Always (iOS) / background (Android)
        if (access != AccessState.Available)
            return;                                         // queries would be answered "denied"

        var reg = await locationPush.Register();            // throws PlatformNotSupportedException off iOS/Android
        await api.SaveLocationPushToken(reg.Token, reg.Platform, reg.Capabilities);
    }

    public IReadOnlyList<LocationQueryRecord> History => locationPush.GetRecentQueries(); // newest first
}

public class MyLocationPushDelegate(MyApi api) : LocationPushDelegate
{
    // token rotated (and first registration) - resend it
    public override Task OnTokenChanged(LocationPushRegistration reg) => api.SaveLocationPushToken(reg.Token, reg.Platform, reg.Capabilities);

    // ANDROID ONLY - return false to refuse; the server gets "denied". Never called on iOS (no C# runs there).
    public override Task<bool> OnQuery(LocationQuery query) => Task.FromResult(!this.PausedSharing);

    // Android: right after the reply. iOS: on the next app launch/foreground, from the extension's queue.
    public override Task OnReplied(LocationQueryRecord record) => Task.CompletedTask;
}
```

## Wire contract (must match the server)

- **iOS push**: `apns-push-type: location`, topic `{bundleId}.location-query`, priority 10, to the token from
  `Register()` (lowercase hex). Body: `{"aps":{}, "shinyLocationQueryId":"…", "shinyLocationQueryReplyUri":"…", …}`.
- **Android push**: high-priority FCM data message `{ shinyLocationQueryId, shinyLocationQueryReplyUri, … }` to the FCM token.
- Every other top-level **string** value (not `aps`) becomes `LocationQuery.Data`.
- **Reply**: `POST {replyUri}`, `Content-Type: application/json`, camelCase, every key always present:
  `{ "queryId", "outcome": "ok"|"denied"|"timeout"|"unavailable", "latitude", "longitude", "horizontalAccuracy",
  "altitude", "verticalAccuracy", "speed", "course", "timestamp" (ISO-8601 UTC), "platform": "ios"|"android" }` -
  numbers and timestamp are null unless `ok`.
- The reply URL is **opaque** - normally one-time and server-signed; never build or parse it on the device.
- Outcomes: `denied` = no permission / refused / unregistered; `timeout` = no fix in `Timeout`; `unavailable` =
  location off or no fix possible.
- Server side: `Shiny.Extensions.Push` (`ILocationQueryService`, `MapLocationQueryReplies`) - see the
  `shiny-extensions-push` skill.

## Conventions

1. Use `ILocationPushManager` from DI; never call `CLLocationManager.StartMonitoringLocationPushes` yourself.
2. No `#if IOS` around the API - catch `PlatformNotSupportedException` from `Register` or hide the feature by platform.
3. Prefer signed reply URLs over `UpdateReplyHeaders` / `LocationPushConfig.ReplyHeaders`: on iOS static headers are
   stored in the app group container (file protection until first unlock, not the keychain).
4. Don't promise "OnQuery" on iOS, and don't expect `OnReplied` on iOS before the app runs again.
5. Testing: `simctl push` never starts extensions - iOS location push needs a real device with the entitlement. On
   Android, an FCM data message (or handing a `PushNotification` with the keys to the registered
   `IPushMessageHandler`s) exercises the whole path.
