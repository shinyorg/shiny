# BLE client bug-fix round (area: ble-client)

None of the code touched here has changed since v7.3.2, so every user-visible fix gets a release note (none are
"unreleased").

## 1. Items

| Scan item | Status | Files | What changed / why skipped |
|---|---|---|---|
| T1 #11 Linux manufacturer/service data | fixed | `Shiny.BluetoothLE.Linux/Bluez/BluezDeviceProperties.cs` (new), `BleManager.cs`, `AdvertisementData.cs` | One `a{sv}` property reader (by `ref Reader`, `SkipVariant` for unknowns) used by InterfacesAdded, PropertiesChanged and GetManagedObjects; ManufacturerData / ServiceData read via `ReadVariantValue()` and converted. PropertiesChanged is merged over what the device last advertised, so RSSI updates keep the beacon payload. Handlers keep IsCompletion-first and never throw. |
| T1 #12 Beacons share one scan | fixed | `Shiny.Beacons/Platforms/Shared/BeaconScanFeed.cs` (new), `BleScanBeaconRangingManager.cs`, `BleScanBeaconMonitoringManager.cs` | Internal ref-counted feed per `IBleManager` (ConditionalWeakTable, no public API change). Runs the ranging (low latency) config while anything ranges, the monitoring config otherwise, restarting the scan when that changes; a scan error goes to every consumer (monitoring keeps its retry). |
| T1 #14 `RxExtensions.ToTask` | fixed | `Shiny.BluetoothLE/Extensions_Rx.cs`, `Platforms/Windows/Peripheral.cs` | Completion without a value faults with `InvalidOperationException` (Rx semantics, chosen so callers get a clear error rather than a default `0` RSSI); subscription and token registration released on completion; already-cancelled token returns a cancelled task without subscribing. Windows `ReadRssi()` now throws `NotSupportedException` (as Blazor does) instead of an empty sequence. |
| T1 #15 ManagedScan subscription | fixed | `Managed/ManagedScan.cs` | Scan subscription added to the disposer; `Stop()` nulls it. |
| T1 #16 new scan evicts held peripherals | fixed | `Platforms/Apple/BleManager.cs`, `Platforms/MacOS/BleManager.cs`, `Platforms/Android/BleManager.cs` | Evicted wrappers go to a `WeakReference` cache; a later lookup revives the one the app still holds (Apple also re-takes the `CBPeripheral.Delegate`). Unheld wrappers are still collected. |
| T3 Linux 16-bit UUID expansion | fixed | `Bluez/BluezUuid.cs` (new), `Peripheral.cs` | Service / characteristic / descriptor lookups compare normalized 128-bit UUIDs. |
| T3 Linux service filter + StopScan | fixed | `BleManager.cs` | Filter (normalized, also matches service-data UUIDs) applies to every report, not only already-known devices. `StopScan()` tears the active scan down (matches, discovery) via a `ScanSession`. |
| T3 Linux disconnect tracking / AutoConnect | fixed | `Peripheral.cs` | `Connect` adds a match on the device's own PropertiesChanged (removed by `CancelConnection`); status changes are de-duplicated; auto-reconnect skips the replay before filtering, is not stacked by repeated `Connect`, and retries a failed `Device1.Connect` every 2 s while armed. |
| T3 Linux dispose race on AddMatchAsync | fixed | `BleManager.cs` (ScanSession.Track), `Peripheral.cs` (notify, connection watch) | A match that lands after dispose is disposed immediately. |
| T3 Windows DeviceWatcher Updated/Removed (mod. conf.) | fixed | `Shiny.Bluetooth/Platforms/Windows/WindowsBluetoothManager.cs` | Documented WinRT behaviour (devices after initial enumeration need Added+Updated+Removed handlers). NOTE: this is the classic `Shiny.Bluetooth` package, not BLE client - outside my listed projects but assigned to me; two no-op handlers only. |
| T3 Android Scan with adapter off | fixed | `Platforms/Android/BleManager.cs` | Throws `BleException` before claiming the scan when `BluetoothLeScanner` is null; a StartScan failure resets `IsScanning` and disposes the result subscription. |
| T3 Android late disconnect from closed GATT | fixed | `Platforms/Android/Peripheral.cs` | `OnConnectionStateChange` ignores callbacks whose `gatt` is not the current client (`JNIEnv.IsSameObject`). |
| T3 Android out-of-order state emissions | fixed | `Platforms/Android/Peripheral.cs` | One continuation chain instead of a `Task.Run` per callback - still off the binder thread, now in order. |
| T3 `ble.js` short UUIDs | fixed | `wwwroot/ble.js` | `toUuid()` expands 16/32-bit (and `0x`) via `BluetoothUUID.canonicalUUID` for requestDevice, services, characteristics, descriptors, notify keys. |
| T3 BrowserPeripheral notify subscribers | fixed | `Platforms/Net/Browser/BrowserPeripheral.cs`, `ble.js` | One shared (Publish/RefCount) subscription per characteristic, retired when the last subscriber leaves or it fails; JS also removes a previous listener before adding one. |
| T3 McuMgr late multi-fragment response | fixed | `Shiny.BluetoothLE.McuMgr/BleSmpTransport.cs` | A new frame must start with a read/write-response op and the pending request's group (checked once the header is complete); stale responses of the same group are still assembled whole and dropped. |
| T4 HeartRateSensor | fixed | `Extensions_Characteristics.cs` | Subscribes to notifications and parses the UINT8/UINT16 flag. Behaviour change: now a stream (it was a single read that failed on real sensors). |
| T4 WriteCharacteristicBlob stale bytes | fixed | `Extensions_Characteristics.cs` | Writes exactly the bytes each read produced, in a fresh array per segment. |
| T4 Windows WhenStatusChanged distinct | fixed | `Platforms/Windows/Peripheral.cs` | `.DistinctUntilChanged()`. |
| T4 Browser StopScan | fixed | `Platforms/Net/Browser/BrowserBleManager.cs` | Keeps the active scan and disposes it (calls JS `stopScan`). |
| T4 TxPower 0 / int.MinValue | fixed | Android `AdvertisementData.cs`, Linux `AdvertisementData.cs`, Browser `JsScanResult.cs` + `BrowserAdvertisementData.cs` + `ble.js` | Null when absent everywhere (Apple/Windows already were). Browser: additive `JsScanResult.HasTxPower` (public DTO, flagged) - Web Bluetooth's `null` txPower/rssi could not deserialize into the `int` fields at all, so ble.js now sends `0` + `hasTxPower`. |
| T4 Android PairingRequest leak | fixed | `Platforms/Android/Peripheral_Pairing.cs` | Disposes the intent subscription before throwing on `CreateBond` failure; filters intents by `Uuid` rather than wrapper identity. |
| T4 AccessorySetup 0x180D vs CBUUID | fixed | `AccessoryFilterValidator.cs`, `Platforms/iOS/AccessorySetupManager.cs` | `ToCBUuidString` normalizes (strip `0x`/braces/whitespace) before `CBUUID.FromString`. |
| T4 Windows hard-coded -80 dBm filter | fixed | `Platforms/Windows/BleManager.cs` | SignalStrengthFilter thresholds removed. |
| T4 Linux advertising registration race | skipped | - | Advertising is BLE Hosting (`Shiny.BluetoothLE.Hosting.Linux`); the Linux client has no advertising code. Left for the hosting agent. |
| Follow-up: Eddystone shares the beacon scan | fixed | `Shiny.Beacons/Platforms/Shared/BeaconScanFeed.cs`, `BleEddystoneScanner.cs`, `BeaconScanConfigFactory.cs` (`CreateShared`), `IBeaconConverter.cs` + `EddystoneConverter.cs` (new, parsing moved out of the scanners) | The feed now fans out raw scan results to three consumer kinds (ranging, monitoring, Eddystone), each converting with its own RSSI filter set. Scan config covers what is subscribed: Eddystone alone filters on FEAA as before; with iBeacon it is the union of the filters (Android: Apple manufacturer filter + FEAA; elsewhere unfiltered unless `ServiceUuids` are set, since a service filter would hide iBeacons). `BleEddystoneScanner` keeps its public ctor/API but no longer caches a `Publish().RefCount()`: `IBleManager.Scan` is cold and the feed forgets a failed scan, so a later `WhenFrameReceived()` starts a new scan instead of receiving the old error. `BleBeaconScanner` (public) is unchanged in behaviour, now uses `IBeaconConverter`. |
| Follow-up: Linux client L2CAP read buffer | fixed | `Shiny.BluetoothLE.Linux/Bluez/L2CapSocket.cs` | `ReadBufferSize` 4096 -> 65535 (max LE CoC SDU), matching the hosting side; a SOCK_SEQPACKET read silently drops what does not fit the buffer. |
| T4 ManagedBeaconScan list race | fixed | `Shiny.Beacons/Managed/ManagedBeaconScan.cs` | List mutations (batch apply, stale sweep, clear) under one lock. |

Also: fixed a pre-existing CS8602 in `Extensions_Characteristics.StandardIntObservable` (`x.Data!`), and `IsScanning`
tidy-ups in the touched scan paths.

Not done / for the lead:
- Linux: `StopDiscovery` after a stop is fire-and-forget and can race a scan started right after it (pre-existing).

## 2. Release notes

#### BluetoothLE
- type=fix platform=Linux: Scan results now carry manufacturer data and service data from BlueZ, so iBeacon, Eddystone and any manufacturer-data filter work on Linux; RSSI updates keep the device's last advertisement instead of reporting an empty one.
- type=fix platform=Linux: Short UUIDs such as `180D` now match in `GetService`, `GetCharacteristic`, descriptors and scan filters - BlueZ reports only the full 128-bit form, so these lookups failed before.
- type=fix platform=Linux: A scan filtered on service UUIDs no longer lets newly discovered devices through unfiltered, and `StopScan()` now actually stops BlueZ discovery instead of only clearing `IsScanning`.
- type=fix platform=Linux: A connected peripheral now reports its own disconnects (and auto-reconnects) after the scan has stopped; before, connection changes were only seen while a scan was running.
- type=fix platform=Linux: Disposing a scan or notification subscription while it was still starting no longer leaks its D-Bus match.
- type=fix: `ReadRssiAsync` and the other `*Async` helpers no longer hang forever when the operation completes without a value - they now fail with `InvalidOperationException` - and they release their cancellation-token registration when they finish and don't start the operation at all when the token is already cancelled.
- type=fix platform=Windows: `ReadRssi()` on a connected peripheral now throws `NotSupportedException` (Windows only reports RSSI on scan results) instead of completing silently.
- type=fix: `IManagedScan.Stop()` now stops the underlying BLE scan, so a following `Start()` no longer fails with "There is already an existing scan".
- type=fix platform=iOS: Starting a new scan no longer replaces an `IPeripheral` the app is holding - before, the new wrapper took the native delegate and `ConnectAsync` on the held peripheral timed out (also on Mac Catalyst, macOS and Android).
- type=fix platform=Android: `Scan()` while Bluetooth is off now fails with a `BleException` instead of leaving `IsScanning` stuck true and every later scan failing.
- type=fix platform=Android: A late disconnect callback from a GATT client that was already closed no longer tears down the new connection that replaced it.
- type=fix platform=Android: Connection state changes are now delivered in order; quick connect/disconnect pairs could arrive reversed and leave `WhenStatusChanged()` reporting a dropped link as connected.
- type=fix platform=Android: `PairingRequest()` no longer leaks its broadcast subscription when the bond can't be started.
- type=fix platform=Android: `IAdvertisementData.TxPower` is now null when the advertisement has no TX power level instead of `int.MinValue`.
- type=fix platform=Windows: Scans no longer silently drop peripherals weaker than -80 dBm.
- type=fix platform=Windows: `WhenStatusChanged()` no longer emits the same state twice in a row.
- type=fix: `HeartRateSensor()` now subscribes to Heart Rate Measurement notifications and returns the beats per minute (8 or 16-bit); before, it tried to read the notify-only characteristic and returned the flags byte.
- type=fix: MCUmgr: the rest of a late multi-fragment SMP response no longer breaks framing for the next request, which used to time out.
- type=fix platform=Linux: L2CAP channels no longer cut incoming packets (SDUs) larger than 4096 bytes short; the read buffer now holds the largest LE credit-based SDU (65535 bytes).
- type=fix: `WriteCharacteristicBlob()` no longer writes leftover bytes from the previous chunk when the stream returns a short read or at the end of the stream.
- type=fix platform=Blazor: Short UUIDs such as `180D` now work for chooser filters, services, characteristics and descriptors - Web Bluetooth rejected them before.
- type=fix platform=Blazor: Two subscribers to the same characteristic's notifications no longer receive every value twice, and the first to unsubscribe no longer stops notifications for the other.
- type=fix platform=Blazor: `StopScan()` now stops the browser's advertisement scan, and `TxPower` is null (not 0) when an advertisement has none; advertisements without a TX power or RSSI no longer fail to deserialize.

#### Beacons
- type=fix: Ranging and monitoring now share one BLE scan on Android, Windows, Linux and Blazor - ranging used to throw "There is already an active scan" while monitoring ran, and monitoring kept failing while ranging ran.
- type=fix: Eddystone scanning (`IEddystoneScanner.WhenFrameReceived()`) now shares the same BLE scan as ranging and monitoring, so reading Eddystone while ranging or monitoring no longer fails with "There is already an active scan" on Android and Linux; and after one scan error, later subscribers start a new scan instead of failing immediately with the old error.
- type=fix: `ManagedBeaconScan` no longer corrupts its beacon list when a batch of sightings and the stale-beacon sweep run at the same time.

#### Accessory Setup
- type=fix platform=iOS: A `ServiceUuid` written as `0x180D` (accepted by validation) no longer fails the picker - it is normalized before it reaches `CBUUID`.

#### Classic Bluetooth
- type=fix platform=Windows: `Discover()` now finds devices that appear during the inquiry, not only the ones Windows had cached.

Note: the MCUmgr note is filed under `#### BluetoothLE` (prefixed "MCUmgr:") at the coordinator's request - there is
no `#### MCUmgr` heading in `client/release-notes.mdx`.

## 3. Docs changes

- `src/content/docs/client/ble/` (the client feature pages): wherever `HeartRateSensor()` is shown, describe it as a
  notification stream (bpm per measurement), not a read; any sample that reads `2A37` and uses `Data[0]` is wrong.
  Mention that `ReadRssi()` throws `NotSupportedException` on Windows and Blazor, that `TxPower` is null when absent,
  and that Windows no longer applies a -80 dBm scan filter. Linux page/section: short UUIDs work, scan results include
  manufacturer/service data, disconnects are reported after a scan stops.
- `src/content/docs/client/beacons/`: ranging, monitoring and Eddystone scanning share one BLE scan (Android/Windows/Linux/Blazor) - ranging
  while monitoring is supported; Linux beacons now work (they returned nothing before).
- `src/content/docs/client/accessorysetup/` (if it lists accepted UUID forms): `0x180D` accepted on both platforms.

## 4. Build / test results

Builds (all succeeded, 0 errors, no IL2xxx/IL3xxx warnings in any log; remaining warnings are pre-existing):
- `dotnet build src/Shiny.BluetoothLE/Shiny.BluetoothLE.csproj -f` net11.0, net11.0-android, net11.0-ios,
  net11.0-maccatalyst, net11.0-macos, net11.0-tvos, net11.0-windows10.0.19041.0 (`-p:EnableWindowsTargeting=true`)
- `dotnet build src/Shiny.BluetoothLE.Linux/Shiny.BluetoothLE.Linux.csproj`
- `dotnet build src/Shiny.Beacons/Shiny.Beacons.csproj -f` net11.0, -android, -ios, -maccatalyst, -macos, -windows
- `dotnet build src/Shiny.BluetoothLE.AccessorySetup/...csproj -f` net11.0, -android, -ios
- `dotnet build src/Shiny.BluetoothLE.McuMgr/...csproj`
- `dotnet build src/Shiny.Bluetooth/Shiny.Bluetooth.csproj -f net11.0-windows10.0.19041.0 -p:EnableWindowsTargeting=true`

Tests (all passed):
- `tests/Shiny.BluetoothLE.Tests` (NEW, added to Shiny.slnx) - 18 passed: ToTask (first value, empty faults, error,
  pre-cancelled token doesn't subscribe, cancel/result dispose the subscription), heart-rate parsing + notify,
  WriteCharacteristicBlob (exact bytes, short reads), ManagedScan Stop/Dispose stop the scan.
- `tests/Shiny.BluetoothLE.Linux.Tests` (NEW, added to Shiny.slnx) - 24 passed: UUID normalization/equality;
  a real D-Bus PropertiesChanged message built with Tmds' writer and parsed with Tmds' reader (internal parser via
  reflection, pinned to the central Tmds version) - manufacturer/service data, an unhandled property between them,
  reader left in place; merge, filter, TxPower null.
- `tests/Shiny.Beacons.Tests` - 87 passed (3 new SharedBeaconScanTests with a fake manager that refuses a second
  concurrent scan).
- `tests/Shiny.BluetoothLE.McuMgr.Tests` - 33 passed (new late-continuation-fragment test).
- `tests/Shiny.BluetoothLE.AccessorySetup.Tests` - 34 passed (new ToCBUuidString theory).
- `tests/Shiny.BluetoothLE.Common.Tests` - 117 passed; `tests/Shiny.Bluetooth.Tests` - 39 passed.
- `tests/Shiny.TrimTests/run.sh` - 18/18 passed trimmed, including 3 new BLE scenarios (no-TX-power advertisement,
  StopScan stops the browser scan, two notify subscribers share one browser subscription).

Follow-up commit (Eddystone on the shared feed, Linux L2CAP buffer, MCUmgr note moved):
- Builds: `src/Shiny.Beacons` all 6 TFMs (net11.0, -android, -ios, -maccatalyst, -macos, -windows with
  `-p:EnableWindowsTargeting=true`) and `src/Shiny.BluetoothLE.Linux` - 0 errors, no IL warnings, no new warnings.
- Tests: `Shiny.Beacons.Tests` 90 passed (3 new: Eddystone + ranging share one scan with a config that keeps iBeacons;
  Eddystone alone filters on FEAA; a scan error is not replayed to a later `WhenFrameReceived()` subscriber),
  `Shiny.BluetoothLE.Tests` 18 passed, `Shiny.BluetoothLE.Linux.Tests` 24 passed. No browser code changed, so
  TrimTests were not rerun.

Not verified: anything needing hardware - Linux/BlueZ (the CLAUDE.md "verify on a real bus" step was not run),
Android GATT callback ordering, Apple delegate re-take, Windows watcher behaviour.
