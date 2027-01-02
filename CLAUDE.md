# Shiny Client for .NET — Working Notes

Guidance for maintaining this repo. This is the **core monorepo** — many modules ship from `src/`
(e.g. Core/Foundation, Jobs, Locations, Notifications, Push, BluetoothLE + BLE Hosting, HTTP
Transfers, Stores, Configuration, DI). Code lives in `src/`, tests in `tests/`, the published Claude
Code skills in `skills/` (one per module, e.g. `shiny-jobs`, `shiny-locations`, `shiny-push`, …),
and the public documentation site in a **separate** repo at `~/Desktop/dev/documentation` (rendered
to https://shinylib.net).

## Documentation site

The public docs live in a **separate repo**: `~/Desktop/dev/documentation` (Astro / Starlight).
Every module in this monorepo lives under **one docs folder**, `src/content/docs/client/`, with one
subfolder per module (URLs are `/client/<module>/...`):

- Feature pages: `src/content/docs/client/<module>/*.mdx` — `core/`, `ble/`, `blehosting/`,
  `beacons/`, `locations/`, `discovery/`, `wifi/`, `vpn/`, `screenrecorder/`, `contactstore/`,
  `calendarstore/`, `jobs/`, `notifications/`, `push/`, `liveactivities/`, `httptransfers/`,
  `datasync/`, `wearables/`, `configuration/`, `printing/`, `inapppurchases/`, `calldirectory/`.
- Release notes: **one shared file**, `src/content/docs/client/release-notes.mdx`. Every package
  ships under the same version, so notes are grouped `## v<major>` → `### <version> - <date>` →
  `#### <Component>` (e.g. `#### BluetoothLE`, `#### Push Notifications`). Add your note under the
  right component heading in the current version, creating either heading if it isn't there yet.
- Menu (sidebar): `src/sidebar-topics.mjs` — the modules stay spread across their topics
  (Foundation, Hardware & Connectivity, Device Data, Background & Delivery, MAUI App, Data &
  Storage), and every module's **Release Notes** item links to the same `client/release-notes`
  page. Add/update the relevant node when you add a feature page. A new `jumpTo` module node also
  needs a matching entry in `src/data/libraryCatalog.ts` (homepage library explorer) — `astro build`
  fails without it.
- Moving or renaming a page needs a redirect in `astro.config.mjs`.

Docs folders outside `client/` (e.g. `foundation/`, `stores/`, `di/`, `mauihost/`, `permissions/`)
belong to other repos.

### Required updates for EVERY fix & feature

A change is not "done" until these are in sync:

1. **readme.md** (repo root) — reflect new/changed behavior.
2. **Skill** (`skills/<shiny-module>/`) — the agent-facing "how to generate correct code" doc for
   that module; update the trigger keyword list when a new public API is introduced.
3. **Docs site** — update the relevant module's feature page and add a **release note** under that
   module's component heading in `client/release-notes.mdx`.

### AppDeviceBridge (`~/Desktop/dev/appdevicebridge`)

AppDeviceBridge exposes Shiny modules to a hosted web app as HTTP **bridges** (`Shiny.AppDeviceBridge.<Bridge>` +
`.<Bridge>.Client`, consuming Shiny packages at `$(ShinyVersion)` in its `Directory.Packages.props`). When a public API
is **added or changed** - a new module (e.g. Call Directory, Game Center) or a new member on a bridged one (e.g. a
notification `ChannelAction` option) - check whether it belongs there and, if it does, add or update the bridge in the
same piece of work, following that repo's `CLAUDE.md` (contracts start in the `.Client` project; regenerate the
TypeScript clients; register in the simulator's `BridgeCatalog`; tests, skill, readme, docs and its own release
note). Only bridge what a page drives while it is open - **background-only modules are not bridged** (e.g. Jobs is no
longer a bridge); for a module with both, bridge the foreground surface only. Skip it as well when a page already has
the capability through a standard web API (e.g. Gamepad - the W3C Gamepad API works in the WebView) or the API only
makes sense from native code (DI/hosting, build tooling, server packages). If the
bridge needs an unpublished Shiny package, say so rather than pinning a beta silently.

### Trim / AOT

`Directory.Build.props` sets `IsTrimmable` + `IsAotCompatible` on every `src/` library (not `*.Build` /
`*.SourceGenerators`), so don't repeat them in a csproj. A full build of `Build.slnf` has **zero** `IL2xxx`/`IL3xxx`
warnings - keep it that way. Fix with annotations (`[DynamicallyAccessedMembers]` matching what the callee needs) or a
`JsonTypeInfo<T>` / `JsonNode` API; a reflection-only public API gets `[RequiresUnreferencedCode]` +
`[RequiresDynamicCode]` next to a safe overload. `[UnconditionalSuppressMessage]` only with a justification that is
actually true (see `Platforms/Net/Browser/JsInProcessExtensions.cs`).

Zero warnings doesn't cover browser code: JSInterop serializes `[JSInvokable]` parameters, `object` arguments and
the element/nested types of `InvokeAsync<T>` results by reflection **without warning**, and trimming then removes
constructors and getters (Gamepad, BLE scan results, multipart HTTP uploads and ScreenRecorder all shipped broken
this way: fine in Debug, broken in a Release publish). Rules for `Platforms/Net/Browser`:

- Anything that isn't a primitive (string, number, bool, `byte[]`, an object reference) crosses as a `JsonElement`
  read or written through a source-generated `JsonSerializerContext` (`[JSInvokable] void OnX(JsonElement x)`,
  `InvokeAsync<JsonElement>`, `JsonSerializer.SerializeToElement(...)` for arguments). Match JSInterop's options:
  camelCase, case-insensitive.
- **`tests/Shiny.TrimTests/run.sh`** publishes a console app trimmed the way Blazor WebAssembly is (full trimming,
  reflection JSON on) and drives each module's real browser code through a fake `JSRuntime` and JSInterop's own
  dispatcher. CI and `release.yml` run it before Build. Add a scenario when you add or change browser interop, using
  only the public API an app would call (a scenario that also calls a sibling method can keep a type alive and hide
  the bug). It is trimmed-only on purpose: JSInterop isn't native-AOT compatible, and Blazor's AOT (Mono) keeps
  reflection.
- **`run.sh --no-reflection`** publishes it with reflection-based JSON off (`JsonSerializerIsReflectionEnabledByDefault=false`),
  what a .NET MAUI browser head using `Platform.Maui.Web.JSInterop` runs with: the fake runtimes then resolve only
  primitives, so a payload type missing from the module's generated context throws. Every module passes it and CI runs
  both modes - never read or send a typed payload through JSInterop directly, even a flat record returned straight
  from `InvokeAsync<T>`: with reflection off that throws too.

### Release notes

Notes use the `<RN>` component (`import RN from '/src/components/ReleaseNote.astro'`), with
`type="feature|enhancement|fix|chore"`, an optional `breaking` flag, and an optional
`platform="iOS|Android|Windows|…"`. Group under a `## v<major>` heading; newest version section
stays at the top. Use a `### <version> - TBD` heading for unreleased work and promote it to a dated
heading when cutting the release.

**Never write a release note for a sample-app fix.** Release notes describe the *shipped library*.
Changes confined to `samples/` get no note — fix the sample, and only add a note if the same change
also altered library behavior or documented guidance (write the note about *that*, not the sample).

## Releasing

`main` is the only working branch (`v5`/`v6` and older are left as they are). Versions come from git tags, not the
repo - there is no `version.json` / Nerdbank.GitVersioning:

- Push a `v7.0.0` (or `v7.0.0-beta.1`) tag on a `main` commit, or run the **Release** workflow by hand with a version
  (it creates the tag). `release.yml` builds `Build.slnf` with `-p:Version=<tag>`, pushes every package to NuGet
  (trusted publishing) and creates a GitHub release with generated notes. A `-suffix` makes both prerelease.
- **CI** (`ci.yml`) builds every push / PR to `main` the way a release does and publishes nothing. Its runner
  and toolchain pins match `release.yml` - bump them together.
- CI, releases and the Blazor sample deploy run on a **self-hosted Mac runner** (label `self-hosted`) - far faster, and
  GitHub's macOS arm64 capacity kept cancelling jobs before any runner picked them up. Only a pull request **from a
  fork** runs on GitHub's `xcode-27` image - the repo is public, so fork code must never reach the self-hosted machine.
  Keep that guard (`head.repo.full_name != github.repository`) on any workflow a pull request can trigger. That Mac uses its own selected
  Xcode (the `Select Xcode` step is hosted-only) and gets .NET in the runner's tool cache, not `~/.dotnet`.
- `skills/` syncs to shinyorg/skills only as the last job of a release (`release.yml` calls `sync-skills.yml`), so
  the published skills always match a shipped version. Run **Sync Skills** by hand to re-sync without releasing.
- Untagged builds are `0.0.0-dev` (`Directory.Build.props`).
- When you tag, promote the `### <version> - TBD` heading in `client/release-notes.mdx` to the release date.

## In-App Purchases (`Shiny.Mobile.InAppPurchases` + `.Server`)

App Store / Google Play **in-app purchases** (consumables, non-consumables, auto-renewable subscriptions) - NOT Apple
Pay / Google Pay card payments, which go through a payment processor and get no store notifications. Namespaces are
`Shiny.InAppPurchases` / `Shiny.InAppPurchases.Server` (package names keep `Mobile`, like Live Activities).

- **Client** targets `net11.0` (contracts only), `-ios`, `-tvos`, `-android`. tvOS compiles `Platforms/iOS` and uses the
  same xcframework (it carries tvOS slices); `AppStore.showManageSubscriptions(in:)` doesn't exist on tvOS, so
  `ShowManageSubscriptionsAsync` throws `PlatformNotSupportedException` there (`#if TVOS` / `#if os(tvOS)`). `InAppPurchaseManager` in `Platforms/iOS` and
  `Platforms/Android` is an `IShinyStartupTask`, so out-of-band updates (Ask to Buy, pending payments, renewals,
  refunds) reach `IPurchaseDelegate` from launch. Android uses `AndroidPlatform` for the current activity and main
  thread. No MAUI or Essentials APIs here - only `samples/Sample.InAppPurchases.Maui` references MAUI.
- **StoreKit 2 bridge**: StoreKit 2 is Swift-only and StoreKit 1 is deprecated, so `native/ShinyStoreKit` is a small
  `@_cdecl` C-ABI Swift shim that exchanges JSON with C# through `[UnmanagedCallersOnly]` callbacks (no bgen, trim/AOT
  safe). `build.sh` compiles it with `swiftc` into `native/ShinyStoreKit/build/ShinyStoreKit.xcframework` (no Xcode
  project); the csproj runs it on macOS when the Swift changes and ships it through `NativeReference` plus an explicit
  `CreateBindingResourcePackage` step, because the SDK only makes the `.resources.zip` sidecar for binding projects.
- **Nothing auto-finishes**: apps verify `Purchase.VerificationData` server-side, grant, then
  `FinishPurchaseAsync(purchase, consume)`. Google refunds unacknowledged purchases after 3 days. Consumable vs
  non-consumable is decided at finish time because Google Play does not model it.
- **`AccountToken` is a `Guid`** - Apple `appAccountToken` (UUID) and Google `obfuscatedAccountId`
  (`ToString("N")`) - and round-trips into server notifications.
- **Server**: BCL-only crypto, AOT-compatible, `TreatWarningsAsErrors`. Webhooks return non-2xx when a handler throws
  so the stores retry; de-duplication is keyed on Apple `notificationUUID` / Pub/Sub `messageId` and recorded only
  after handlers succeed. Tests: `tests/Shiny.Mobile.InAppPurchases.Server.Tests`.
- `Xamarin.Android.Google.BillingClient` is held at `9.1.0`: later binding revisions require AndroidX.Fragment 1.9 and
  Play Services Location 121.4, above this repo's central pins.
- `samples/Sample.InAppPurchases.Maui/readme.md` is the store setup / testing / production walkthrough - update it when
  setup steps, config keys, endpoints or store behavior change. Docs: `client/inapppurchases/` (Getting Started, Store
  Setup, Server).

## Game Center (`Shiny.GameCenter`)

Achievements / leaderboards / friends over GameKit (iOS, Mac Catalyst, macOS) and Play Games Services v2 (Android).

- **The queue, key mapping and de-duplication live in `Infrastructure/GameCenterManager.cs`**, compiled on every TFM and
  unit-tested on `net11.0` through a fake `IGameServicesProvider` (`tests/Shiny.GameCenter.Tests`). Providers only
  translate. Progress is absolute steps, never deltas - keep it that way so retries stay idempotent.
- **`Xamarin.GooglePlayServices.Games.V2` is pinned at 121.0.0.4**: 122.x pulls Play Services Base 118.11 ->
  AndroidX.Fragment 1.9, above this repo's pins. Neither version binds `PlayersClient`, the `Player`/`Achievement`/
  `LeaderboardScore` interfaces, or `getScoreHolder()` - those go through `Platforms/Android/PlayGamesJni.cs`, and buffer
  items are read as the bound `AchievementRef` / `LeaderboardScoreRef` via `JavaCast`. Use the `*Immediate` client calls
  so the queue only clears once Google has the data.
- **Apple UI goes through `GKAccessPoint.TriggerAccessPoint`** - `GKGameCenterViewController` is obsoleted in the 26 SDKs
  and is only kept for single-leaderboard views on iOS/Catalyst < 18. `GKLocalPlayer.LoadFriendsListAsync()` is the
  iOS 14.5 `loadFriends`; the binding's `LoadFriendsAsync` / `LoadFriendPlayersAsync` are the deprecated ones.

## AirPlay (`Shiny.AirPlay`)

AirPlay **audio** only - mirroring/video need FairPlay and are out of scope on every platform. All protocol code is
managed and shared (`Protocol/`); platforms only supply `IAirPlayPlatform` (speaker output, system audio capture,
route picker, background work).

- **Two sender transports, chosen per device** (`AirPlayDeviceParser.PreferredProtocol`): RAOP (AirPlay 1, ALAC
  "uncompressed" frames, AES-CBC + the AirPort RSA key when `et` lacks 0) and AirPlay 2 realtime audio (type 96,
  NTP timing, HomeKit transient pair-setup or pair-verify, ChaCha20-Poly1305 RTSP + RTP). The receiver is RAOP only.
- **Crypto is managed** (`Protocol/Crypto`: TweetNaCl-style Ed25519/X25519, SRP-6a, managed ChaCha20-Poly1305
  fallback) because the BCL lacks them on some targets. The ALAC decoder is a port of Apple's Apache-2.0 reference.
  `AirPortKey` embeds the widely published AirPort Express key (from shairport-sync) - receiving needs it.
- **Testing against real receivers:** macOS's own AirPlay Receiver (ControlCenter) owns ports 5000/7000 on the
  Mac and answers 403 to transient pairing unless set to "Anyone on the same network", so Docker port mapping of
  shairport-sync is useless here. Put the probe *and* shairport-sync on one Docker bridge network instead
  (`mikebrady/shairport-sync:classic` with `-o stdout` for RAOP). shairport-sync's AirPlay 2 build rejects NTP
  streams ("ntp stream handling is not implemented") - it only proves pair-setup; the AirPlay 2 audio leg needs an
  Apple TV / HomePod. pyatv (`atvremote --manual ... --protocol raop stream_file=`) is a handy third-party sender
  for the receiver.

## Uno Platform hosting (`Shiny.Hosting.Uno` + `.WebAssembly`)

Shiny runs inside the Uno.Extensions.Hosting container; `samples/Sample.Uno` (Uno.Sdk 7, Skia renderer) is the reference app.
Uno 7 / Uno.Extensions 8 is the first line that supports net11.0 (Uno.Sdk 6.7 stops at net10.0).

- **Uno's Android types differ per renderer.** Under `SkiaRenderer` (the Uno template default since 6) `NativeApplication` /
  `ApplicationActivity` live in `Uno.UI.Runtime.Skia.Android.dll`, under the native renderer in `Uno.UI.dll` - never
  ship a Shiny subclass of either; the app keeps its own and calls `StartShiny<App>()` / forwards to `Host.Lifecycle`.
- **Skia `NativeApplication` creates the App only when an activity starts** (native creates it in its constructor),
  and both call `OnLaunched` only then. That is why the host is built from `Application.OnCreate` through Shiny's own
  `IApplicationBuilder` (`Infrastructure/ShinyApplicationBuilder.cs`) - Uno's `ApplicationBuilder` is internal, needs
  the App and creates a `Window` in its constructor. Keep `Build()` idempotent: `NavigateAsync` calls it again.
- **Shiny.Notifications' default `NewTask | ClearTask` blanks an Uno Skia app on tap** (the window is not re-hosted
  in the recreated activity) - Uno guidance is `NewTask | ClearTop | SingleTop`.
- **The WASM shim must hand out in-process object references** (`UnoJSObjectReferenceJsonConverter`): Shiny's browser
  modules read `mod as IJSInProcessObjectReference`, which Blazor's runtime satisfies the same way.
- **Verify the WASM head from a published folder** served by a static server - the Uno dev server returned 404s here,
  and browsers cache the boot manifest, so republish to a new folder/port rather than trusting a reload.
- The sample turns off `CentralPackageTransitivePinningEnabled` because Uno.Sdk's implicit packages clash with this
  repo's central pins. Uno.Sdk 7's implicit AndroidX (AppCompat 1.8.0, Fragment 1.9.0) is above the repo pins, so it
  no longer overrides `AndroidXActivityVersion` / `AndroidXAppCompatVersion` (Uno.Sdk 6.7 needed both raised).
- Uno 6.7's iOS (Skia) runtime had no scene delegate, and the iOS 27 SDK traps apps without scene adoption - the iOS
  head built but could not run on iOS 27 simulators. Not yet re-checked on Uno 7.

## Linux / D-Bus (Tmds.DBus.Protocol)

The Linux packages that reference `Tmds.DBus.Protocol` (`Shiny.BluetoothLE.Linux`,
`Shiny.BluetoothLE.Hosting.Linux`, `Shiny.Gps.Linux`, `Shiny.Net.Wifi.Linux`, `Shiny.Net.Vpn.Linux`,
`Shiny.Notifications.Linux`, `Shiny.ScreenRecorder.Linux`) talk to BlueZ, NetworkManager, the
notification service and the portals through it. Its low-level API fails in ways that
compile cleanly, pass on a dev machine, and only break against a real system bus. Three of these shipped
in `Shiny.BluetoothLE.Linux` 5.7.0 and made every scan fail on any machine where BlueZ already knew a
device. Hold these rules:

1. **`Reader` and `MessageWriter` are `ref struct`s — pass them by `ref`.** A helper declared
   `this Reader reader` advances a *copy*: the caller's position never moves, the next read takes a
   value as a property name, and parsing throws `DBusReadException: Invalid variant signature`.
   Helpers are `this ref Reader reader` (see `Bluez/DbusExtensions.cs`), and writer helpers take
   `ref MessageWriter` (as `Hosting.Linux`'s `GattObjects` already do).
2. **Skip a variant with `ReadVariantValue()` alone** — use the `SkipVariant()` extension. It reads
   the variant's own signature, so `ReadSignature()` before it reads the signature twice. The typed
   readers (`ReadStringVariant`, `ReadInt16Variant`, …) are the opposite: `ReadSignature()` then the
   raw value. Don't mix the two.
3. **In an `AddMatchAsync` / `Watch*Async` handler, check `IsCompletion` before anything else —
   never `n.Exception != null`.** On a value notification, reading `Exception` *throws*
   (`Check IsCompletion before accessing Exception`), and **a handler that throws disconnects the whole
   connection**. For BlueZ that silently ends discovery, notifications and every other call on that
   connection, a few milliseconds after it starts. Any parsing in a handler goes inside `try` and
   reports to the subscriber (`ob.OnError`) rather than throwing.

### Verifying a Linux change

Unit tests and a macOS build prove none of the above — the first hardware run does. Check against a
real bus (a Pi is the usual target):

- **Test the package, not a swapped DLL.** Dropping one rebuilt assembly into a published app fails
  with `BadImageFormatException` whenever the working tree differs from the published package's
  commit. Instead, clone the release commit into a scratch directory, apply only the fix, and pack it
  with `-p:Version=<released version>` so it is exactly the released version (releases up to 6.6.0
  used Nerdbank - pack those commits with `-p:PublicRelease=true` instead, as Nerdbank ignores
  `-p:PackageVersion`). Then restore the consumer against a scratch feed, using `RestoreConfigFile` and
  `NUGET_PACKAGES` environment variables so no real `NuGet.config` or package cache changes.
- **A small file-based console app** (`#:package`, `#:property PublishAot=false`, `SelfContained`,
  `PublishSingleFile`, `dotnet publish -r linux-arm64`) copied to the device exercises the library
  with nothing else in the way.
- **Ask the connection why it died:** `DBusConnection.DisconnectedAsync()` completes with the reason
  — that is what named rule 3. `dbus-monitor --system` shows the calls and a client's `NameLost`, and
  `btmon` shows BlueZ's own management commands (such as a `Stop Discovery` nobody asked for).
- **Compare against the system tool** (`bluetoothctl scan on`, `nmcli`, `busctl`) to separate "the
  hardware can't" from "the library doesn't".

## Device tests (`tests/Shiny.DeviceTests` + `.Runner`)

End-to-end suites that run inside a real app on a simulator/emulator/device, driven through the MAUI DevFlow agent
(an `org.shiny.devicetests` agent extension) by a host runner that also moves the simulated location, sends simctl
pushes, relays BLE peer commands and serves the HTTP/data-sync/printer fixtures. `tests/Shiny.DeviceTests/readme.md`
has the details; `tests/Shiny.DeviceTests/run.sh <ios|android|maccatalyst>` builds, installs and runs. Not in
`Build.slnf`.

- A missing capability is a **skip with a reason**, never a failure (`ctx.RequireCapability`, `RequireRealDevice`).
  A failing test is either a library bug or a test bug - triage before touching `src/`.
- Run on a **dedicated simulator** (`--device <udid>`): if another app takes the foreground iOS suspends the test
  app and its agent stops answering.
- This Mac has no Simulator.app, so simulators are headless: DevFlow's `ui alert` can't see system prompts and
  nobody can tap one. Anything that prompts must be pre-granted (`simctl privacy`, `adb pm grant`) or avoided -
  notifications use iOS **provisional** authorization for this reason. `simctl privacy grant` kills the app (the
  runner relaunches it).
- `simctl push` rejects silent (`content-available` only) pushes - that test skips on the simulator.
- `simctl push` never runs a Notification Service Extension: CoreSimulatorBridge hands the payload to
  `usernotificationsd` as `addNotificationRequest`, skipping the APNs path that launches it. Verify
  `ShinyNotificationService.swift` changes by calling the class directly from a macOS `swiftc` harness instead.
- An incremental iOS build does not always regenerate the app's `Info.plist`; after editing it, delete
  `obj/Debug/net11.0-ios` and `bin/Debug/net11.0-ios` before trusting a run.
- The DevFlow agent's HTTP server needs a `Content-Length` - send buffered `StringContent`, not `JsonContent`.
- Newer DevFlow agents refuse mutating calls (409 "take control") without a lease; the test app sets
  `RequireMutationLease = false` in `MauiProgram.cs` because the runner is its only driver.
- **Location prompts:** an unanswered prompt stays "in flight" in `locationd` across relaunches and reinstalls, and
  every later request is "ignored because another authorization effort is already in flight". Reboot the simulator
  to clear it. Wait ~20 s after `bootstatus` before launching, or SpringBoard's unlock covers the app and it is
  suspended mid-run. `xcrun simctl spawn <udid> log show --predicate 'eventMessage CONTAINS "#AuthPrompt"'` shows
  what `locationd` did with each request.
- On iOS 27 the app stays `Active` (and its scene `ForegroundActive`) while the always-upgrade prompt is up - no
  `WillResignActive` - and an always `CLServiceSession` never shows that upgrade itself. Shiny's location
  `RequestAccess` therefore waits (30 s cap) only on the first upgrade request and records that it asked.
- The iOS 27.2 simulator has **no region monitoring**: `CLMonitor` reports every condition `Unmonitored` at once and
  `CLLocationManager.StartMonitoring` fails with `kCLErrorRegionMonitoringFailure`, even with always granted. The
  geofence transition tests skip there (`Tests/Geofencing/RegionMonitoring.cs`); they need a real device.

## Windows / Linux notification smoke test (`tests/Shiny.Notifications.Smoke`)

Sends real notifications through `Shiny.Notifications` (Windows toasts) or `Shiny.Notifications.Linux` (freedesktop
D-Bus) and checks them against the OS - on Windows against `ToastNotificationManager.History`. Needs a signed-in desktop
session, so it is not in `Build.slnf` or CI. From this Mac, `tests/Shiny.Notifications.Smoke/run-vm.sh windows|linux`
runs it in the Parallels VMs (the `windows-linux-vms` skill). Run it after changing either platform's notification code.

## Blog posts (only when explicitly requested)

Do **not** write blog posts automatically as part of a fix/feature. Write them **only when the user asks**. When asked to blog a feature, produce **two** posts — first the docs-site version, then adapt it for the personal blog.

### 1. Docs site — `~/Desktop/dev/documentation`

- File: `src/content/docs/blog/YYYY/MM/<slug>.mdx` (current year/month folders; create the month folder if needed).
- Frontmatter:
  ```yaml
  ---
  title: '...'
  description: '...'
  date: YYYY-MM-DD
  authors:
    - allanritchie
  tags:
    - Release        # or Feature, AI, etc.
  ---
  ```
- Body is MDX. Reuse components where relevant, e.g. `import NugetBadge from '/src/components/NugetBadge.astro';` then `<NugetBadge name="Shiny.Jobs" />` (use the module package you're writing about).
- Voice: product/release-note tone — what shipped, breaking changes, code samples, how to use it. **No hero image** on this site.

### 2. Personal blog — `~/Desktop/dev/blog` (adapt the docs post)

- File: `src/content/blog/YYYY/MM/<slug>.mdx` (note: `content/blog`, not `content/docs/blog`).
- Frontmatter (different schema — see `src/content.config.ts`):
  ```yaml
  ---
  title: '...'
  description: '...'
  pubDate: 'Mon DD YYYY'                          # e.g. 'Jun 15 2026'
  heroImage: '../../../../assets/<slug>-hero.svg'
  tags: ['Shiny', '.NET MAUI']
  ---
  ```
- Voice: rework the docs post into a personal, first-person narrative ("Here's something that shouldn't be hard but is…", "So I built…") — story/motivation up front, not a dry changelog.
- **Hero image is required.** Create `src/assets/<slug>-hero.svg`:
  - SVG, `viewBox="0 0 1200 630"`, `width="1200" height="630"`.
  - Match the house style: dark navy/indigo gradient background (`#0f172a` → `#1e1b4b`), cyan/green/violet accent gradients, subtle glow filters, the feature name as the headline. Crib an existing one (e.g. `datasync-hero.svg`, `documentdb-orleans-hero.svg`) as a starting template.

## Blazor sample embedded in the docs ("Try It In Blazor")

The docs site (`~/Desktop/dev/documentation`, shinylib.net) hosts pages of `samples/Sample.Blazor` live inside documentation pages. The sample stays deployed **cross-origin** at `https://shinyorg.github.io/shiny/` (`.github/workflows/deploy-blazor-sample.yml`); the docs load a page in an iframe with `<BlazorSample app="shiny" route="<route>" />` (`src/components/BlazorSample.astro`, sample URLs in `BLAZOR_SAMPLES` in `src/consts.ts`). Pages embedded today: BLE scan, GPS, push, HTTP transfers, printing and screen recording.

- **`?embed=1`** makes `App.razor` swap `MainLayout` for `Layout/EmbedLayout.razor` (detected once by `Layout/EmbedMode.cs`, so in-app links stay embedded). EmbedLayout drops the sample's navigation and hides a page's first `<h1>` (the docs page has the title). Anything a page needs from `MainLayout` (a service host, a startup call) must be in EmbedLayout too.
- **Styling is `wwwroot/css/app.css`** - a self-contained design system implementing the Bootstrap class names the
  pages use (no Bootstrap is loaded), light/dark through `html[data-theme]`. `index.html` sets the theme before first
  paint (standalone: saved choice or OS; embedded: `?theme=`) and must keep the `Sample.Blazor#[.{fingerprint}].styles.css`
  link - without it `EmbedLayout.razor.css` never loads and embedded pages show their own title. The sidebar and home
  page both read `Layout/SampleCatalog.cs`; add a new demo page there.
- **`wwwroot/js/embed.js`** talks to the docs page over `postMessage`: it sends `shiny-embed:ready` and `{ type: 'shiny-embed:size', height, fill }`, and accepts `{ type: 'shiny-embed:theme', mode }` (put on `<html data-theme>`) and `{ type: 'shiny-embed:navigate', route }` (a sample route only) from shinylib.net / localhost. `?theme=` sets the starting scheme. The same protocol is used by every shinyorg sample — change it in all of them and in the docs component together.
- **Sizing:** It sizes to its content: the docs grows the frame to fit, so the embedded document never scrolls. A page that scrolls itself marks its root `.demo-fill` and the docs keeps the frame at its fixed height instead.
- **Routes are a public contract.** The docs link these routes; renaming or removing a page breaks a docs page, so update the docs repo in the same change.

