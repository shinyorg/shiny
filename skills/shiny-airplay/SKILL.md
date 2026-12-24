---
name: shiny-airplay
description: Generate code using Shiny.AirPlay to discover AirPlay devices, stream audio (app PCM or the whole device's audio) to AirPlay speakers, Apple TV, HomePod and Macs, pair with PIN-protected devices, and make an app an AirPlay audio receiver, on iOS, Android, Mac Catalyst, macOS, Windows and Linux - plus the system AirPlay route picker on Apple platforms
auto_invoke: true
triggers:
  - airplay
  - air play
  - airplay 2
  - airplay audio
  - airplay speaker
  - airplay receiver
  - airplay sender
  - stream to airplay
  - send audio to apple tv
  - stream to homepod
  - stream to apple tv
  - cast audio to airplay
  - airplay from android
  - airplay from windows
  - airplay from linux
  - make my app an airplay speaker
  - receive airplay
  - shairport
  - raop
  - _raop._tcp
  - _airplay._tcp
  - dacp
  - AVRoutePickerView
  - route picker
  - airplay picker
  - IsSystemRouteAirPlay
  - IAirPlaySender
  - IAirPlayReceiver
  - IAirPlayAudioSession
  - IAirPlayReceiverHost
  - IAirPlayIncomingSession
  - IAirPlayCredentialStore
  - AddAirPlaySender
  - AddAirPlayReceiver
  - AirPlayDevice
  - AirPlayConnectOptions
  - AirPlayReceiverOptions
  - StartSystemAudio
  - stream system audio
  - airplay pin pairing
  - airplay screen mirroring
---

# Shiny.AirPlay Skill

You are an expert in Shiny.AirPlay, a cross-platform AirPlay **audio** library: discovering devices,
**streaming audio to AirPlay speakers / Apple TV / HomePod / Macs**, **streaming the whole device's audio**,
**HomeKit pairing** (transient and PIN), and **acting as an AirPlay audio receiver**.

## When to Use This Skill

Invoke this skill when the user wants to:
- List AirPlay devices on the network
- Play their app's audio (a synth, a radio stream they decode, TTS, a game) on an AirPlay speaker or Apple TV
- Send everything a Windows PC, Mac, Android phone or Linux box is playing to AirPlay speakers
- Pair with an Apple TV that shows a PIN
- Turn an Android tablet, Mac, Windows PC or Raspberry Pi into an AirPlay speaker
- Show the system AirPlay picker from an iOS / macOS app, or check whether audio is going to AirPlay
- Ask whether screen mirroring or video is possible (it is not - see below)

## ⚠️ Read this before writing anything

1. **Audio only. No video, no screen mirroring, on any platform.** Mirroring and video need Apple's FairPlay
   keys, which Apple licenses only to hardware makers. `AirPlaySenderCapabilities.ScreenMirroring` and
   `AirPlayReceiverCapabilities.VideoReceiving` exist only to say so - they are never set. On iOS/macOS the
   user starts mirroring from Control Center; an app cannot. Never generate mirroring code.
2. **iOS cannot receive.** `IAirPlayReceiver.Start` throws `AirPlayNotSupportedException` on iOS. Mac Catalyst can.
3. **The receiver is an AirPlay 1 (RAOP) speaker.** Senders can stream to it, but cannot group it into AirPlay 2
   multi-room playback.
4. **Read `Capabilities` off the instance at runtime** and branch on the flags. Don't infer from the target framework.
5. **iOS suspends the app in the background unless it is playing audio itself**, which stops a stream. Streaming
   from iOS is a foreground feature unless the app has its own audio session playing.

## Capability matrix

| | iOS | Mac Catalyst | macOS | Android | Windows | Linux |
|---|---|---|---|---|---|---|
| Discover + stream PCM | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| Stream system audio (`StartSystemAudio`) | ❌ | ❌ | ✅ 13+ (ScreenCaptureKit) | ✅ 10+ (MediaProjection) | ✅ (WASAPI loopback) | ✅ (Pulse/PipeWire monitor) |
| Pairing (Apple TV / HomePod / Mac) | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| System route picker | ✅ | ✅ | ✅ | ❌ | ❌ | ❌ |
| Receive audio | ❌ | ✅ | ✅ | ✅ | ✅ | ✅ |
| Receiver plays to speakers (`Automatic`) | — | ✅ | ✅ | ✅ | ✅ | ✅ needs `libpulse-simple.so.0` |
| Screen mirroring / video | ❌ | ❌ | ❌ | ❌ | ❌ | ❌ |

Linux and other plain .NET hosts use the `net11.0` build. On a plain .NET host that is not Linux (a macOS or
Windows console app on `net11.0`), streaming and Manual receiving work, but there is no speaker output or system
audio capture - use the platform target framework for those.

## Registration

```csharp
services.AddAirPlaySender();     // IAirPlaySender (+ IAirPlayCredentialStore, IMdnsManager)
services.AddAirPlayReceiver();   // IAirPlayReceiver
```

Both pull in `Shiny.Net.Discovery`'s `AddMdns()` if it isn't registered yet.

### Platform setup

- **iOS / Mac Catalyst Info.plist**: `NSLocalNetworkUsageDescription`, and `NSBonjourServices` with `_raop._tcp`,
  `_airplay._tcp`, `_dacp._tcp`. `UIBackgroundModes` `audio` only if the app plays audio itself in the background.
  Sandboxed Catalyst: `com.apple.security.network.client` + `com.apple.security.network.server`.
- **macOS**: sandboxed apps need `com.apple.security.network.client` and `com.apple.security.network.server`.
  `StartSystemAudio` needs the Screen & System Audio Recording permission (`RequestAccess(systemAudio: true)` asks;
  the app must be relaunched after the first grant).
- **Android manifest**: `INTERNET`, `ACCESS_WIFI_STATE`, `CHANGE_WIFI_MULTICAST_STATE`, `FOREGROUND_SERVICE`,
  `FOREGROUND_SERVICE_MEDIA_PLAYBACK`, `WAKE_LOCK`, `POST_NOTIFICATIONS`; for system audio also `RECORD_AUDIO` and
  `FOREGROUND_SERVICE_MEDIA_PROJECTION`. The foreground service and the consent activity merge in automatically.
  Streaming or receiving must start while the app is in the foreground (Android 12+ foreground-service rules).
- **Windows**: the first session / receiver triggers a firewall prompt.
- **Linux**: automatic receiver playback and system audio need `libpulse-simple.so.0` (PulseAudio, or PipeWire with
  pipewire-pulse). Headless boxes use `AirPlayPlaybackMode.Manual`.

## Discover and stream

```csharp
public class SpeakerService(IAirPlaySender sender)
{
    public async Task<AirPlayDevice?> FindAsync(string name, CancellationToken ct)
    {
        await sender.RequestAccess(ct: ct);   // iOS local-network prompt
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            await foreach (var change in sender.Discover(cts.Token))
            {
                if (change.Type != AirPlayDeviceChangeType.Disappeared &&
                    change.Device.SupportsAudio &&
                    change.Device.Name.Contains(name, StringComparison.OrdinalIgnoreCase))
                    return change.Device;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        return null;
    }

    public async Task PlayAsync(AirPlayDevice device, Stream pcm, CancellationToken ct)
    {
        // pcm: signed 16-bit little-endian, 44.1 kHz, stereo, interleaved (session.Format)
        await using var session = await sender.Connect(device, new AirPlayConnectOptions { Volume = 0.5 }, ct);
        await session.SetMetadata(new AirPlayMetadata { Title = "My Track", Artist = "Me" }, ct);
        await session.CopyFrom(pcm, ct);          // Write() paces itself in real time
        await Task.Delay(session.Latency, ct);    // let the device play out its buffer before disposing
    }
}
```

- `Discover` never completes on its own; cancel the token. A device is often reported twice: `Appeared` from one
  advertisement, then `Updated` when the other (`_raop._tcp` / `_airplay._tcp`) arrives. Prefer waiting until both
  ports are known for Apple devices.
- `Write` blocks (asynchronously) while its 500 ms buffer is full, so a loop of `Write` calls streams at real-time
  speed. When the app stops writing, silence is sent so the device's clock keeps running.
- **Only 44.1 kHz / 16-bit / stereo PCM.** Decode and resample before writing - the library does not decode MP3/AAC.
- `Latency` (~2 s) is how far behind the device plays. Wait that long before disposing, or the tail is cut.
- Several sessions at once (one per speaker) are fine, but they are not sample-synchronized with each other.

### Session control

```csharp
await session.SetVolume(0.3);                                   // 0..1
await session.SetProgress(position, duration);                  // device's progress bar
await session.SetMetadata(new AirPlayMetadata { Artwork = jpegBytes, ArtworkMimeType = "image/jpeg" });
await session.Pause(); await session.Resume();                  // Pause drops the device buffer
await session.Flush();                                          // after a seek/skip
session.RemoteCommand += (_, cmd) => { /* Play, Pause, Next... from the speaker's buttons (AirPlay 1 devices) */ };
session.StateChanged += (_, state) => { /* Disconnected / Faulted when the device drops the session */ };
```

## Stream the whole device's audio

```csharp
if (sender.Capabilities.HasFlag(AirPlaySenderCapabilities.SystemAudioCapture))
{
    var access = await sender.RequestAccess(systemAudio: true);
    await using var session = await sender.Connect(device);
    await session.StartSystemAudio();   // Android shows the MediaProjection consent dialog here, every time
    // ... later
    await session.StopSystemAudio();
}
```

- While system audio is running, `Write` throws `InvalidOperationException`.
- Capture keeps playing locally too - the user hears it on both unless they mute the local output.
- Android: apps that opt out of playback capture are silent. Throws `AirPlayPermissionException` if the user declines.

## Pairing (Apple TV / HomePod / Mac)

`Connect` handles **transient** pairing by itself (`AirPlayDevice.Pairing == Transient`). An Apple TV set to require
a code needs a one-time PIN pairing; credentials persist in `IAirPlayCredentialStore`.

```csharp
try
{
    session = await sender.Connect(device);
}
catch (AirPlayPairingRequiredException)
{
    await sender.Pair(device, async ct => await ShowPinPrompt(ct));   // device shows the PIN; return it, or null to cancel
    session = await sender.Connect(device);
}
```

- `AirPlayAccessDeniedException` = the device's own AirPlay access setting refuses this sender. A Mac's AirPlay
  Receiver defaults to "Allow AirPlay for: Current User" (same Apple ID only) - the user has to change it to
  "Anyone on the same network". `AirPlayAuthenticationException` = wrong PIN/password. `RequiresPassword` devices need `AirPlayConnectOptions.Password`.
- The default credential store is a JSON file under `IPlatform.AppData` holding this app's Ed25519 private key
  (owner-only - 0600 in a 0700 folder - on Linux/macOS; not encrypted). For keychain/keystore storage register your own `IAirPlayCredentialStore` **before** `AddAirPlaySender()`.
- `Unpair(device)` forgets the stored pairing; `IsPaired(device)` checks.

## System route picker (iOS, Mac Catalyst, macOS)

```csharp
if (sender.Capabilities.HasFlag(AirPlaySenderCapabilities.SystemRoutePicker))
    await sender.ShowSystemRoutePicker();       // AVRoutePickerView - routes the app's own AVAudioSession/AVPlayer output
var onAirPlay = sender.IsSystemRouteAirPlay;
```

The OS never tells the app which device was picked, and this is unrelated to `Connect` sessions.

## Receiving

```csharp
public class SpeakerHost(IAirPlayReceiver receiver)
{
    IAirPlayReceiverHost? host;

    public async Task StartAsync()
    {
        if (!receiver.Capabilities.HasFlag(AirPlayReceiverCapabilities.AudioReceiving))
            return;   // iOS

        await receiver.RequestAccess();
        this.host = await receiver.Start(new AirPlayReceiverOptions("Kitchen")
        {
            Playback = receiver.Capabilities.HasFlag(AirPlayReceiverCapabilities.AutomaticPlayback)
                ? AirPlayPlaybackMode.Automatic
                : AirPlayPlaybackMode.Manual,
            Password = null,                                  // or require one
            WhenBusy = AirPlaySessionPolicy.Replace           // or Reject a second sender (Replace closes the old sender's connection)
        });

        this.host.SessionStarted += (_, s) =>
        {
            s.MetadataChanged += (_, m) => Console.WriteLine($"{m.Title} - {m.Artist}");
            s.VolumeChanged += (_, v) => Console.WriteLine($"volume {v:P0}");
        };
    }

    public ValueTask StopAsync() => this.host?.DisposeAsync() ?? ValueTask.CompletedTask;
}
```

- **Manual mode**: `await foreach (var frame in session.ReadAudio(ct))` yields s16le PCM at playback time (already
  ordered, de-jittered, gaps filled with silence). Volume is *not* applied - read `session.Volume`.
  `ReadAudio` throws in Automatic mode.
- `session.SendCommand(AirPlayRemoteCommand.Next)` controls the sender when `CanSendCommands` is true (DACP).
- One receiver per app; `Start` throws if one is running. Dispose the host to stop advertising.
- `host.Name` may differ from the requested name if the network already had one (mDNS renaming).
- The receiver accepts ALAC or L16, mono or stereo, 8-192 kHz (ALAC frames up to 4096); anything else is refused
  with 415. It serves at most 16 connections at once, closes a connection with no playing session after 60 s idle,
  and caps request bodies (artwork) at 4 MB - 64 KB until the sender authenticates when `Password` is set.
- A second SETUP from the same sender ends its previous session first (`SessionEnded`, then `SessionStarted`).

## Common mistakes

- Writing PCM at a rate other than 44.1 kHz / 16-bit / stereo - it plays at the wrong speed or as noise.
- Disposing the session right after the last `Write` - the last ~2 s are lost. Wait `session.Latency`.
- Expecting `Discover` to finish - it streams until cancelled.
- Generating screen mirroring, video or photo code - not possible; explain FairPlay licensing instead.
- Starting a receiver on iOS - check `AudioReceiving` first.
- Calling `Write` during `StartSystemAudio`.
- Using `AirPlayPlaybackMode.Automatic` on a headless Linux box without libpulse-simple - `Start` throws; use Manual.

## Exceptions

| Exception | Meaning |
|---|---|
| `AirPlayNotSupportedException` | Not possible on this platform/device (iOS receiving, no system audio, FairPlay-only device) |
| `AirPlayPermissionException` | Permission/consent missing or declined (system audio) |
| `AirPlayPairingRequiredException` | Call `Pair` with the device's PIN first |
| `AirPlayAccessDeniedException` | The device's AirPlay access setting refuses this sender (Mac on "Current User", Apple TV limited to its home) - pairing won't help |
| `AirPlayAuthenticationException` | Wrong password/PIN |
| `AirPlayException` | Base type: unreachable device, refused session, already-running receiver |
