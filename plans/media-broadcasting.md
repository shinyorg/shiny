# Plan: Media broadcasting (casting and streaming video / audio / app views)

Status: **research** - nothing here is committed work. Recommendations are marked as such; nothing below has been
decided by the maintainer beyond the goal itself.
Last updated: 2026-12-04

## Goal

Broadcast **video and/or audio** from a Shiny app - including **a single view from the app's own UI** - to TVs,
speakers, browsers and remote viewers, across as many platforms as possible.

## Where the repo stands today

| Piece | State | Relevance |
|---|---|---|
| `Shiny.AirPlay` | Shipped | AirPlay **audio** send (RAOP + AirPlay 2 realtime) and RAOP receive. Mirroring/video are out of scope (FairPlay). |
| `Shiny.ScreenRecorder` (+ `.Linux`) | Shipped | Screen + mic + system audio capture, but **only to an MP4 file** - no live frame/segment output. |
| `Shiny.Net.Discovery` | Shipped | mDNS/DNS-SD **and SSDP** - finds Chromecasts (`_googlecast._tcp`), DLNA renderers, Roku, DIAL devices. |
| `Shiny.Net.HttpServer` | Separate repo/package | Embedded HTTP/1.1-3 server on every platform incl. MAUI - can serve HLS segments to receivers. |
| Google Cast | **Nothing** | No Cast sender/receiver anywhere in the repo or docs. Discovery can find devices but not control them. |

## Discovery 1: Google Cast platform support

Google ships **sender** SDKs for three targets only:

| Platform | Official sender | Notes |
|---|---|---|
| Android | Cast SDK (Play Services) | Most complete (Cast button, controllers, media notification). No Play Services (Fire, Huawei) = nothing. |
| iOS / iPadOS | Google Cast iOS SDK | Needs local network permission + `NSBonjourServices` for `_googlecast._tcp` and `_<APPID>._googlecast._tcp`. |
| Web | Web Sender SDK | Chrome / Chromium only (desktop + Android). Not Safari, Firefox, or any iOS browser. |
| Windows / macOS / Linux | **None** | Only via a Chromium browser (tab or web-app casting). |

Receivers: Chromecast, Google TV / Android TV, Cast-enabled TVs/speakers. Custom receivers are HTML5 apps.

**Unofficial route:** CASTV2 (protobuf over TLS, port 8009, mDNS discovery) is reverse-engineered and implemented in
pychromecast, node-castv2, go-chromecast and SharpCaster (.NET). It runs anywhere with sockets, can launch the Default
Media Receiver or a custom receiver, load media and control playback/volume. Senders do not have to pass Cast device
authentication (that proves the *receiver* is genuine). Lost: Google's UI, tab/screen mirroring, any protocol-stability
guarantee.

**Implication for Shiny:** a managed CASTV2 sender (shaped like `Shiny.AirPlay`: shared `Protocol/`, thin platform
layer) would cover Windows, macOS, Linux, Android and iOS. Blazor WASM has no raw TCP/TLS, so web would wrap Chrome's
Web Sender SDK over JS interop (Chromium only).

## Discovery 2: alternatives to AirPlay and Google Cast

### Open standards

| Option | What | Notes |
|---|---|---|
| **DLNA / UPnP AV** | Push media URL to a MediaRenderer; SOAP control (AVTransport, RenderingControl). | Widest install base (TVs, AVRs, Sonos, Kodi, VLC). "Play this URL", inconsistent vendor quality. SSDP discovery. |
| **Matter Casting** | Content Launcher / Media Playback / Application Launcher clusters. | Amazon-backed (Fire TV). Cross-vendor future, thin adoption today. |
| **DIAL** | Discover a TV, launch an app on it. | App launch only; playback is your TV app's job. SSDP. |
| **Miracast** | Wi-Fi Direct screen mirroring. | Windows (Win+K), many TVs, Samsung/others on Android (stock Android dropped it after 6.0). Never on Apple. OS feature, not an app API. |
| **Bluetooth A2DP** | Audio to a BT speaker. | Universal, OS-owned route, single device, higher latency. |
| **W3C Remote Playback / Presentation API** | Browser picks Cast/AirPlay. | The realistic web option besides Chrome's Cast SDK. |

### Vendor local APIs

| Vendor | Interface |
|---|---|
| Roku | External Control Protocol - HTTP :8060, SSDP. Keys, app launch, media via Roku Media Player. |
| Samsung Tizen | WebSocket remote :8001/:8002 (pairing token) + DLNA. |
| LG webOS | SSAP WebSocket :3000 (pairing). App launch, media, volume, toasts. |
| Sonos | Local UPnP (AVTransport...) + cloud Sonos Control API. |
| Denon/Marantz HEOS | HEOS CLI, Telnet :1255. |
| Yamaha MusicCast | Local HTTP JSON. |
| Kodi | JSON-RPC (HTTP/WebSocket). |
| Snapcast | Open-source synced multi-room audio, JSON-RPC control. |

### Closed (partner/certification required) - out of scope

Spotify Connect (eSDK, cannot push your own audio), Alexa Multi-Room Music / Fire TV SDKs, AirPlay receiver
certification and Cast built-in (hardware makers).

## Discovery 3: live broadcasting video / audio

The deciding questions are **audience** and **acceptable latency**.

### A. Screens and speakers in the room (LAN)

| Target | Live video | Live audio | Latency |
|---|---|---|---|
| Google Cast | Receiver plays an HLS/DASH URL you serve; custom receiver can do WebRTC. | Same, incl. speaker groups. | HLS 2-6 s, WebRTC < 0.5 s |
| AirPlay | Third-party video needs FairPlay or Apple's player: on iOS, `AVPlayer` + `AVRoutePickerView` with an HLS URL. | AirPlay 2 realtime (what `Shiny.AirPlay` does), multi-room. | ~2 s buffered |
| DLNA / UPnP | HTTP URL (HLS or chunked MPEG-TS); live support varies per TV. | Same | Seconds, inconsistent |
| Miracast | True live mirroring | Yes | Low, OS-level only |
| Snapcast | - | Synced multi-room | ~1 s, tunable |
| RTP multicast | One stream, N receivers, no server | Yes | Low; multicast over Wi-Fi is unreliable |

### B. Many viewers anywhere (internet)

| Approach | How | Latency |
|---|---|---|
| RTMP / SRT ingest -> platform | Push to YouTube Live, Twitch or own server; it fans out HLS/DASH. | 3-30 s |
| LL-HLS / DASH origin + CDN | Short segments over HTTP. | 2-6 s |
| WebRTC + SFU (LiveKit, mediasoup, Janus) | Interactive, any browser; SFU fans out. | < 0.5 s |
| WHIP / WHEP | Standard WebRTC push/pull handshake (most SFUs, OBS). | < 0.5 s |

### The common pipeline

1. **Capture** - camera, mic, screen, system audio, or an app view (below).
2. **Encode** on hardware - H.264/HEVC + AAC/Opus: MediaCodec (Android), VideoToolbox (Apple), Media Foundation
   (Windows), GStreamer/VA-API (Linux).
3. **Package** - HLS segments, RTP/WebRTC track, or RTMP/SRT.
4. **Deliver** - serve it, push it, or tell a receiver where to fetch it.

**Recommendation:** serve **LL-HLS from `Shiny.Net.HttpServer`** - one URL plays on Chromecast, DLNA TVs, AirPlay (via the
iOS system player) and any LAN browser. Add **WebRTC via WHIP** for sub-second latency or internet scale. The missing
repo piece is step 3: `ScreenRecorder` needs a live encoded-frame / segment output alongside the MP4 writer.

## Discovery 4: broadcasting a view from the app

Two distinct mechanisms.

### Option 1 - render the view to frames, then stream (works with every "you supply the stream" target)

| Platform | Fastest frame source for one view |
|---|---|
| Android | `MediaCodec.createInputSurface()` -> `surface.lockHardwareCanvas()` -> `view.draw(canvas)` per frame. GPU straight into the encoder, zero copy - best case. `PixelCopy` for `SurfaceView` / `TextureView`. |
| iOS / Mac Catalyst | ReplayKit `RPScreenRecorder.startCapture` (app-only `CMSampleBuffer`s, no system prompt), crop to the view frame. `drawViewHierarchy` / `layer.render(in:)` are per-view but CPU-bound (~15-30 fps). |
| macOS | ScreenCaptureKit with a window filter + crop, or `layer.render`. |
| Windows | `Windows.Graphics.Capture` on the window (GPU) + crop. WinUI `RenderTargetBitmap` is per-element but slow. |
| Skia UIs (SkiaSharp, Uno Skia, Avalonia) | Render the visual tree to an offscreen surface - trivial and identical everywhere. |
| MAUI `CaptureAsync()` | Encoded image - stills only, too slow for video. |

Gotchas: DRM/protected content (`AVPlayerLayer`, `FLAG_SECURE`) and some hardware video layers render **black**;
keep frames on the GPU into the encoder (IOSurface-backed `CVPixelBuffer` pool, Android input surface); the view must be
laid out (can be offscreen, must exist).

### Option 2 - second-screen APIs (OS owns the transport, app owns the content)

| Platform | API | Targets |
|---|---|---|
| iOS / iPadOS | External display scene role - a second `UIWindow` hosts any view. | AirPlay (Apple TV / AirPlay TVs), HDMI. User starts Screen Mirroring from Control Center; the app cannot start it but takes over the screen once connected. **The only practical way to put an app view on AirPlay video** - sidesteps FairPlay. |
| Android | `android.app.Presentation` on a `DisplayManager` display. | Miracast, wired. Cast Remote Display API is deprecated; Cast mirroring does not reliably appear as a display. |
| Windows | Second window on a projected display (`ProjectionManager`). | Miracast, monitors. |
| Web | W3C Presentation API (second page on the receiver). | Chromecast from Chrome. |

### Mapping

- AirPlay + own view -> **external display scene** (option 2).
- Chromecast / DLNA / browsers / internet -> **frame capture** (option 1) + HLS or WebRTC pipeline.
- Miracast / Windows projection -> **Presentation / second window** (option 2).

## Recommended shape (proposal)

| Work item | Package (tentative) | Notes |
|---|---|---|
| Live output from capture | `Shiny.ScreenRecorder` | Encoded-frame / segment stream alongside the MP4 file; add a **view frame source** next to screen/camera/mic. |
| HLS (LL-HLS) packager + serving | new, on `Shiny.Net.HttpServer` | One URL for Cast / DLNA / AirPlay system player / browsers. |
| DLNA / UPnP AV controller | new | Easiest win - SSDP already in `Shiny.Net.Discovery`; plain HTTP/SOAP; managed, AOT-friendly; covers non-AirPlay/non-Cast TVs. |
| Google Cast sender | new, `Shiny.AirPlay`-style | Managed CASTV2 on Windows/macOS/Linux/Android/iOS; Web Sender SDK wrapper for Blazor (Chromium only). |
| Second-screen wrapper | new, small | "Display connected -> here is a window for your view" over the iOS external display role, Android `Presentation`, Windows projection, W3C Presentation API. |
| WebRTC / WHIP | later | Sub-second latency and internet scale via an SFU. |
| Matter Casting, Roku / Samsung / LG drivers | later | Behind a common "cast target" abstraction. |

Target coverage with DLNA + Cast + AirPlay: nearly every TV/speaker a user owns.

## Constraints to carry forward

- Trim/AOT: every `src/` library is `IsTrimmable` + `IsAotCompatible`; `Build.slnf` must stay at zero IL warnings.
- AirPlay video/mirroring stays out of scope (FairPlay) - app views reach AirPlay only through the external display role.
- Blazor WASM cannot open raw sockets: anything protocol-level (CASTV2, DLNA SOAP to arbitrary hosts, RTP) is
  native-only; web goes through browser APIs.
- AppDeviceBridge: casting/second-screen is a foreground surface a page could drive - evaluate bridging once an API
  exists (per `CLAUDE.md`).

## Open questions

1. **Audience:** in-room TVs/speakers (seconds of latency fine -> HLS route) or live to many remote viewers
   (-> WebRTC/WHIP or RTMP/SRT)?
2. **Source:** camera, screen, mic, files, or app views - which matter first?
3. Ship a managed CASTV2 sender (all native platforms, unofficial protocol) or wrap Google's SDKs (Android/iOS/Chrome
   only, official UI)?
4. One umbrella module with pluggable targets, or separate packages per protocol (current repo precedent is per-protocol,
   e.g. `Shiny.AirPlay`)?
