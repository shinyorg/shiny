# AirPlay - bug fix round 2

Branch starts at `c79a626a` (the worktree was created at `ab3899f5`; it was clean, so it was reset to `c79a626a` first, as the brief requires).

## Items

| scan item | status | files | what changed / why |
|---|---|---|---|
| 1 (medium) replaced sender's connection stays in an untimed read and holds one of the 16 slots | fixed (unreleased, no note) | `Protocol/Receiver/RaopReceiverServer.cs`, test `Core/HardeningTests.cs` | Each connection has a `Closing` CTS linked into its read loop. When a SETUP on another connection replaces a session, `IncomingSession.CloseConnection()` cancels it, the read ends and the connection is disposed, freeing the slot. A second SETUP on the same connection doesn't close its own connection. The new test fails without the fix. The acceptor cap and the idle-timeout exemption aren't in v7.3.2. |
| 2 (medium) `Close` during a pending `StartSystemAudio` leaks the capture | fixed | `AirPlayAudioSession.cs`, test `Core/AudioSessionTests.cs` (new) | `StartSystemAudio` publishes the capture with `Interlocked.Exchange` and then checks `disposed`. `Close` sets `disposed` before taking the capture. `StopCaptureCore` takes the capture with `Interlocked.Exchange`, so exactly one side stops it. A capture that finishes starting after the session closed is stopped and disposed, and `StartSystemAudio` throws `AirPlayException`. `Close` still doesn't wait on `captureLock`, so a consent dialog never holds up teardown. The new test fails without the fix. |
| 3 (low, platform) Apple output: a stopped engine never consumes buffers, so `Write` loops forever | fixed | `Platforms/AppleShared/AvAudioEngineOutput.cs`, `AppleAirPlayLog.cs` | When `Write`'s 500 ms wait times out while `engine.Running` is false (after an interruption, or a configuration-change restart that failed), it drops the stale queue (generation++) and restarts the engine through the same restart path as the configuration-change handler. If the restart fails, it retries on the next timeout, so playback resumes once the interruption ends. Added log 270. Message 260 no longer says "after a configuration change". Couldn't be tested on device. |
| 4 (low) Windows UDP `SIO_UDP_CONNRESET` ends the control loops | fixed | `Protocol/Rtp/UdpSockets.cs` (new), `Protocol/Rtp/RtpAudioSender.cs`, `Protocol/Receiver/RaopStream.cs` | Added a shared `UdpSockets.Bind`. On Windows it calls `IOControl(SIO_UDP_CONNRESET, false)` before binding. The two duplicated `Bind` helpers now use it. Couldn't be tested on Windows (built for the Windows TFM only). |
| 5 (low) TLV8 fragment merge is O(n²) | fixed | `Protocol/Crypto/Tlv8.cs`, test `Crypto/Tlv8Tests.cs` | `Decode` measures each run of same-type items first, then allocates and copies the value once. The rules are unchanged: adjacent items merge, a later non-adjacent item of the same type replaces the earlier one. Tests cover 16 MB in 255-byte fragments, the replace rule, and a truncated trailing item. |
| 6 (low) credentials file with the private key is world-readable on Linux | fixed (partially: permissions only) | `FileAirPlayCredentialStore.cs`, test `Core/ProtocolHelperTests.cs` | On non-Windows the folder is created 0700 and the temp file 0600 (`UnixCreateMode`, after deleting any stale temp file), then moved into place. A file an earlier version left with a looser mode is tightened to 0600 on load. A Keychain/Keystore default is a product decision and wasn't done. Apps can still register their own `IAirPlayCredentialStore`, as the docs say. |
| 7 (low) `PulseMonitorCapture.Stop` frees `pa_simple` under a blocked read | fixed | `Platforms/Net/PulseMonitorCapture.cs` | The capture thread now owns the handle and frees it after its last read returns. `Stop` only clears the run flag and waits up to 1 s. Each `Start` gets its own run flag, so a thread still stuck in a read can't pick up a later start's flag, and two loops can't share a handle. Nothing reaches `onPcm` after `Stop`. Couldn't be tested on Linux. |

No extras.

## Release notes

#### AirPlay
- type=fix: Starting system audio capture while the session was closing could leave the capture running after the session ended (on Android the MediaProjection, the foreground-service notification and the locks stayed on; on macOS the recording indicator stayed on). The capture is now stopped and `StartSystemAudio` throws.
- type=fix platform=iOS|Mac Catalyst|macOS: The receiver went silent for the rest of a session after an audio interruption, or after the audio engine failed to restart when the output device changed. It now drops the stale audio and restarts the engine, and playback resumes.
- type=fix platform=Windows: One ICMP "port unreachable" reply could end the RTP control loop, after which lost packets were never resent for the rest of the session (audible dropouts on Wi-Fi). Connection-reset reports are now turned off on the RTP sockets.
- type=fix: Decoding a pairing response split into many TLV8 fragments took quadratic time, so a hostile device on the network could pin a CPU core for minutes when you connected to or paired with it. Decoding is now linear.
- type=fix platform=Linux|macOS: The default credential store wrote the controller's private pairing key with the default file mode (world-readable on most Linux systems). The file is now owner-only (0600 in a 0700 folder), and an existing file is tightened the next time it is opened.
- type=fix platform=Linux: Stopping system audio while PulseAudio/PipeWire was stalled could free the capture stream under a read in progress and crash the process. The capture thread now frees the stream itself once its read returns.

(Item 1 is unreleased 7.4.0 work, so it gets no note.)

## Docs changes

- `src/content/docs/client/airplay/index.mdx`, around line 164 (the credentials paragraph): add that on Linux/macOS the default JSON file is owner-only (0600, in a 0700 folder) but isn't encrypted. A keychain/keystore implementation is still the way to protect the key further.
- Same page, around line 187 (`WhenBusy = AirPlaySessionPolicy.Replace`): optionally say that the previous sender's connection is closed when a new sender takes over.

## Build / test results

- `dotnet test tests/Shiny.AirPlay.Tests`: passed, 184/184, including the 6 new tests.
- New tests fail on the unfixed code: with only `RaopReceiverServer.cs` and `AirPlayAudioSession.cs` reverted, `Receiver_SetupFromAnotherConnection_ClosesTheReplacedConnection` and `SystemAudio_StartingWhileTheSessionCloses_IsStopped` both fail.
- `dotnet build src/Shiny.AirPlay/Shiny.AirPlay.csproj` (net11.0, -android, -ios, -maccatalyst, -macos): 0 errors, no warnings in Shiny.AirPlay (the warnings shown are pre-existing ones in Shiny.Core).
- `dotnet build src/Shiny.AirPlay/Shiny.AirPlay.csproj -p:EnableWindowsTargeting=true -f net11.0-windows10.0.19041.0`: 0 errors, no Shiny.AirPlay warnings.
- Not verified on real hardware: the Apple interruption restart (3), the Windows ICMP behaviour (4) and the Pulse stall (7).
