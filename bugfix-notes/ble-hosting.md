# Bug-fix round: BLE Hosting + Classic Bluetooth

All code touched here shipped before 7.4.0 (no commits to these projects since v7.3.2), so every user-visible fix gets a release note.

## Items

| Scan item | Status | Files | What changed / why skipped |
|---|---|---|---|
| T1 #13 Android `OnExecuteWrite` / descriptor reads | fixed | `Hosting/Platforms/Android/Internals/GattServerContext.cs`, `Android/GattCharacteristic.cs`, new `Hosting/Infrastructure/PreparedWriteQueue.cs` | Prepare requests (`preparedWrite = true`) are queued per central (echoed back in the prepare response, refused past 512 bytes), applied on `OnExecuteWrite(execute: true)` as one assembled write per characteristic, discarded on cancel; the execute request always gets exactly one `SendResponse`. Queue dropped on disconnect / server close. CCCD reads answered with the central's current value (`00 00` / `01 00` / `02 00`). |
| T1 #17 Windows `GattServiceProvider.StartAdvertising` | fixed (mod. conf.) | `Hosting/Platforms/Windows/GattService.cs` | Verified against the WinRT "GATT server" docs ("publish support for the service ... informs the OS that the service should be returned when remote devices perform a service discovery"). `Build()` now calls `StartAdvertising(IsConnectable = true, IsDiscoverable = false)` - not discoverable so the service UUID is not injected into the app's advertisement; `Dispose()` (RemoveService / ClearServices) calls `StopAdvertising()`. Not run on Windows hardware. |
| T3 enum-name parsing after `responded = true` (Android `AndroidExtensions.cs:10`, Apple `GattCharacteristic.cs:250`) | fixed | `Android/AndroidExtensions.cs`, `Android/GattCharacteristic.cs`, `Apple/GattCharacteristic.cs`, new `Hosting/Infrastructure/GattStateExtensions.cs` | Android `ToNative` is an explicit switch (InsufficientResources -> ConnectionCongested, unknown -> Failure); Apple maps through ATT codes (`InvalidAttributeLength` -> 0x0D, `InsufficientResources` -> 0x11, `Failure` -> UnlikelyError). Status is converted before `responded` is set. |
| T3 Apple answers every read failure as `InsufficientEncryption` | fixed | `Apple/GattCharacteristic.cs` | Read errors now return the handler's own `GattState`. |
| T3 L2CAP accept loops spin on persistent errors (Android, Linux) | fixed | new `Hosting/Infrastructure/AcceptLoop.cs`, `Android/BleHostingManager.cs`, `Hosting.Linux/BleHostingManager.cs` | Shared loop: back-off (500 ms x n) after each failure, gives up after 5 consecutive failures, success resets the count, an error after cancel is not a failure. A throwing `onOpen` no longer counts as an accept failure (Android) and the socket is disposed. Linux `continue` removed. |
| T3 Android `IsAdvertising` stuck after start failure | fixed | `Android/BleHostingManager.cs` | `DoAdvertise` clears its callbacks when the start fails. |
| T3 Android `AdvertiseBeacon` overwrites callbacks | fixed | `Android/BleHostingManager.cs` | The "already running" check moved into `DoAdvertise`, so `AdvertiseBeacon` throws like `StartAdvertising` instead of orphaning the running advertisement. |
| T3 Android `ClearServices` leak | fixed | `Android/BleHostingManager.cs` | Dictionary no longer cleared before `Cleanup()` disposes it; `RemoveService` disposes the removed service too. |
| T3 Android `AddService` doesn't await `OnServiceAdded` (mod. conf.) | fixed | `Android/BleHostingManager.cs`, `GattServerContext.cs` | Android docs: add the next service only after `onServiceAdded`; `BluetoothGattServer.addService` refuses while one is pending. Adds are serialized (semaphore), each waits (5 s timeout) for its own callback and throws on a non-success status. Override switched to the non-obsolete `OnServiceAdded(GattStatus, ...)` (checked the Mono.Android 37 metadata: both overloads register `onServiceAdded`). |
| T3 Apple `Restricted` -> `SwitchExpressionException` | fixed | `Apple/BleHostingManager.cs` | `Restricted` -> `AccessState.Restricted`, plus a default arm. |
| T3 Apple `RequestAccess` can hang | fixed | `Apple/BleHostingManager.cs` | Subscribes to `StateUpdated` before re-reading the state (an update in the gap was lost), `RunContinuationsAsynchronously`. |
| T3 Apple per-characteristic `CBPeripheralManager` leak | fixed | `Apple/GattCharacteristic.cs` | Removed the `= new()` field initializer that was immediately overwritten by the constructor. |
| T4 Linux hosting connection-creation race | fixed | `Hosting.Linux/BleHostingManager.cs` | One shared connect task; the connection is only published once connected; a failed connect is disposed and retried by the next caller; dispose resets it. |
| T4 Linux hosting L2CAP 4096-byte truncation | fixed | `Hosting.Linux/Bluez/L2CapSocket.cs` | Read buffer is 65535 bytes (max LE CoC SDU), allocated once per channel. |
| T4 Linux advertising registration race | fixed (hosting side) | `Hosting.Linux/BleHostingManager.cs` | Registration is claimed under a lock before the first await (two concurrent starts both registered); a `StopAdvertising` during the in-flight registration now unregisters it once BlueZ answers instead of leaving it running. `OnAdvertisementReleased` takes the same lock. |
| T4 Mac `sdpDelegate` crash after cancel | fixed | `Bluetooth/Platforms/MacOS/MacBluetoothManager.cs` | The SDP delegate is rooted in a static set until IOBluetooth calls it (or the query fails to start), so a cancelled `Connect` no longer lets it be collected before the late callback. |
| T4 Windows hosting error code truncated | fixed | `Windows/GattCharacteristic.cs` | `RespondWithProtocolError(state.ToAttErrorCode())` instead of `(byte)state` (Failure 257 went out as 0x01 Invalid Handle, InsufficientResources as 0x8F). A successful read with null data now returns an empty value instead of protocol error 0. |
| Follow-up: Apple write batches answered more than once | fixed | `Apple/BleHostingManager.cs`, `Apple/GattCharacteristic.cs` | `WriteRequestsReceived` is now handled once by `BleHostingManager`: requests are grouped per characteristic and assembled by offset (`PreparedWriteQueue`), each handler runs once with the whole value, and the batch gets exactly one `RespondToRequest(requests[0], result)`. Any request to an unhandled characteristic (`WriteNotPermitted`) or past 512 bytes (`InvalidAttributeValueLength`) refuses the whole batch unapplied; otherwise writes apply in order until a handler refuses its part. `WriteRequest.Respond` records the status rather than answering immediately. |
| Follow-up: Android CCCD write with unrecognised value unanswered | fixed | `Android/GattCharacteristic.cs`, new `Hosting/Infrastructure/CccdWrite.cs` | Always answered when `ResponseNeeded`: wrong length -> Invalid Attribute Value Length (0x0D), offset != 0 -> Invalid Offset, reserved bits or a notify/indicate bit the characteristic lacks -> 0xFD "CCCD Improperly Configured" (Core Spec Supplement common profile error). `0x0003` is accepted when both are supported (indications win). Response echoes the written value. |
| T4 Android drops class-of-device major service bits | fixed | `Bluetooth/Platforms/Android/AndroidBluetoothManager.cs`, new `Bluetooth/Infrastructure/ClassOfDeviceBits.cs` | `ClassOfDevice` = `DeviceClass` plus each service bit (13-23) read through `BluetoothClass.HasService`. |

### Found while fixing, not changed

- `Shiny.BluetoothLE.Linux` (client, other agent's area) - check whether its L2CAP socket has the same 4096-byte read buffer.

## Release notes

#### BluetoothLE Hosting
- type=fix platform=Android: Long (queued) writes - which iOS centrals use on their own for values up to 512 bytes - and reads of the notification descriptor (CCCD) went unanswered, so the central timed out after 30 seconds and the link dropped; prepare requests are now buffered per central and handed to the write handler as one value when the central executes them, and CCCD reads return the central's current subscription.
- type=fix platform=Windows: GATT services were created but never published, so no central could see them; each service is now published (connectable) when it is added and unpublished by `RemoveService` / `ClearServices`.
- type=fix platform=Windows: Error statuses sent to a central were truncated to a byte, so `GattState.Failure` went out as "Invalid Handle"; every `GattState` now maps to its ATT error code, and a successful read with no data returns an empty value.
- type=fix platform=iOS: A failed read was always answered with Insufficient Encryption, which makes an iOS central start pairing; the handler's own `GattState` is now returned.
- type=fix platform=iOS: Responding to a write with `InvalidAttributeLength`, `InsufficientResources` or `Failure` threw and the central never got an answer; every `GattState` now maps to an ATT error.
- type=fix platform=Android: Responding with `GattState.InsufficientResources` threw and the central never got an answer; every `GattState` now maps to an Android status.
- type=fix platform=iOS: Reading `AdvertisingAccessStatus` / `GattAccessStatus` threw `SwitchExpressionException` when Bluetooth was restricted (parental controls, MDM); it now reports `AccessState.Restricted`.
- type=fix platform=iOS: `RequestAccess` could wait forever when the Bluetooth state arrived just as it started waiting.
- type=fix platform=iOS: Every hosted characteristic created and leaked its own `CBPeripheralManager`.
- type=fix platform=Android: `IsAdvertising` stayed true after advertising failed to start, so every later `StartAdvertising` was refused as already running.
- type=fix platform=Android: `AdvertiseBeacon` while an advertisement was running replaced it in a way `StopAdvertising` could no longer stop; it now throws "already running" like `StartAdvertising`.
- type=fix platform=Android: `ClearServices` and `RemoveService` left each service's request handlers subscribed.
- type=fix platform=Android: Adding several services back to back failed because Android takes one at a time; `AddService` now waits for Android to confirm each service and fails with its status if it is refused.
- type=fix platform=Android: An L2CAP listener whose accept kept failing retried at 100% CPU forever; it now backs off and stops after five failures in a row, and a channel handler that throws no longer counts as a listener failure.
- type=fix platform=Linux: An L2CAP listener whose accept kept failing retried at 100% CPU forever; it now backs off and stops after five failures in a row.
- type=fix platform=Linux: L2CAP frames larger than 4096 bytes were silently cut short; the whole SDU (up to 65535 bytes) is now received.
- type=fix platform=Linux: Two calls at once at startup could each open a D-Bus connection, or use one that had not finished connecting, and a failed connect was never retried.
- type=fix platform=Linux: Two concurrent `StartAdvertising` calls could both register with BlueZ, and `StopAdvertising` during a registration in flight left the advertisement running; the second start now throws and a stop during registration unregisters it.

- type=fix platform=iOS: A batch of writes - including the parts of a long write - was answered once per request instead of once per batch as CoreBluetooth requires; the batch now gets one answer, and a long write reaches the write handler once with the whole value.
- type=fix platform=Android: A write to the notification descriptor (CCCD) with a value other than off / notify / indicate got no response and the link timed out; it is now answered - `0x0003` subscribes when both are supported, a bad length or an unsupported bit is answered with the matching ATT error.

#### Classic Bluetooth
- type=fix platform=macOS: Cancelling `Connect` during the service query could crash the app when IOBluetooth delivered the late query result.
- type=fix platform=Android: `ClassOfDevice` dropped the major service class bits (audio, telephony, networking, ...); it now carries the full 24-bit value.

## Docs changes

- `src/content/docs/client/blehosting/` - wherever it states Windows hosting is unsupported/a stub (the skill said "Windows throws NotSupportedException for advertising/GATT-server hosting"), say Windows advertises and hosts GATT services; GATT services are published connectable but not added to the advertisement (put the UUID in `AdvertisementOptions.ServiceUuids`); only `OpenL2Cap` throws on Windows.
- Same folder, write-handler section: on Android and Apple a long (queued) write reaches the write handler once with the whole value; `WriteRequest.Offset` is where it starts. Every `GattState` maps to a real ATT error on every platform.
- No change needed for `client/bluetooth` (classic) pages beyond the release notes.

## Build / test results

- `dotnet test tests/Shiny.BluetoothLE.Hosting.Tests` - passed 52/52 after the follow-up (new: GattStateExtensionsTests, AcceptLoopTests, PreparedWriteQueueTests, CccdWriteTests)
- `dotnet test tests/Shiny.BluetoothLE.Hosting.Linux.Tests` - passed 25/25 (new: L2CapSocketTests)
- `dotnet test tests/Shiny.Bluetooth.Tests` - passed 44/44 (new: ClassOfDeviceBitsTests)
- `dotnet build src/Shiny.BluetoothLE.Hosting -f` net11.0, net11.0-android, net11.0-ios, net11.0-maccatalyst, net11.0-macos, net11.0-windows10.0.19041.0 (`-p:EnableWindowsTargeting=true`) - all succeeded, 0 errors, no IL2xxx/IL3xxx warnings.
- `dotnet build src/Shiny.Bluetooth -f` net11.0, net11.0-android, net11.0-macos, net11.0-windows10.0.19041.0 - all succeeded, no IL warnings.
- `dotnet build src/Shiny.BluetoothLE.Hosting.Linux` - succeeded, no warnings.
- Follow-up commit: `dotnet build src/Shiny.BluetoothLE.Hosting -f` net11.0, net11.0-android, net11.0-ios, net11.0-maccatalyst, net11.0-macos - all succeeded, 0 errors, no IL warnings, no new CS warnings in the touched files; Hosting.Linux.Tests 25/25.
- Not run on hardware (Android / iOS / Windows / Linux BlueZ device runs not performed).
