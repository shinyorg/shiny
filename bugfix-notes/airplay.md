# AirPlay bug-fix notes

Area: `src/Shiny.AirPlay`, tests in `tests/Shiny.AirPlay.Tests` (new file `Core/HardeningTests.cs`, 32 tests).
AirPlay shipped in 7.3.0, so every fix here gets a release note (none of these items are new 7.4.0 work).

## 1. Items

| Scan item | Status | Files | What changed |
|---|---|---|---|
| Tier 1 #1 - SDP sample rate / channels unchecked, playout thread crash | fixed | `Protocol/Receiver/RaopSdp.cs`, `RaopStream.cs`, `RaopReceiverServer.cs` | New `RaopSdp.ResolveFormat()` validates codec, sample rate (8-192 kHz), channels (1-2, matching the advertised `ch=2`) and ALAC frame length (<= 4096, which also bounds the 2048-slot jitter buffer; the old limit let one SDP make it ~2 GB). ANNOUNCE answers 415 for a bad format. `RaopStream` validates before taking any socket, and the whole playout-thread body is now inside its `try`, so nothing can escape the raw thread. |
| Tier 1 #2 - Content-Length allocated before auth, no connection cap or timeouts (RTSP + DACP) | fixed | `Protocol/Rtsp/RtspConnection.cs`, new `Protocol/Rtsp/RtspAcceptor.cs`, `RaopReceiverServer.cs`, `Protocol/Dacp/DacpServer.cs` | The body buffer starts at 64 KB and grows only as bytes arrive. `RtspConnection` has new per-connection `MaxBodyBytes`, `IdleTimeout` and `MessageTimeout` (they throw `TimeoutException`). Receiver: 16 connections max, bodies capped at 4 MB (64 KB until the peer authenticates when a password is set), 60 s idle timeout unless the connection owns the playing session, and 30 s to finish a message once it starts. DACP: 8 connections, 4 KB bodies, 30 s idle, 10 s per message. The sender side keeps the old defaults: 16 MB, no timeouts. |
| Tier 3 - repeated SETUP leaks the old stream; constructor leaks on throw | fixed | `RaopReceiverServer.cs`, `RaopStream.cs` | SETUP now ends the connection's own previous session as well as a session from another connection. If the `RaopStream` constructor throws, the server disposes the audio output and answers 415/500 instead of dropping the connection. The constructor disposes the sockets and Aes it already created when a later step fails, and it validates the format before allocating anything. |
| Tier 3 - ALAC decoder / Aes shared by data + control threads | fixed | `RaopStream.cs` | Decryption and decoding are serialized behind a `decodeGate` lock (split out as `DecodeCore`). |
| Tier 3 - accept loops die on one per-client exception | fixed | `RtspAcceptor.cs` (used by `RaopReceiverServer` and `DacpServer`) | One shared accept loop. A failure while setting up one client (e.g. the peer reset before `RemoteEndPoint` was read, which used to escape as `ObjectDisposedException` and silently end the loop) is logged and the client is closed. A `SocketException` from accept backs off 100 ms and carries on. Only cancellation or a stopped listener ends the loop. It also enforces the connection cap. |
| Tier 3 - `RtspClient` matches responses by order, not CSeq | fixed | `Protocol/Rtsp/RtspClient.cs` | A request on the wire now always completes, holding the request lock, even if the caller cancels. The caller just stops waiting (`WaitAsync`), so no response is left behind and no HAP frame is cut in half. Responses are matched by CSeq: stale ones are skipped, one with no CSeq is taken as ours, and one from the future throws. Each exchange has a 30 s timeout. On a timeout the connection is marked unusable and later sends fail fast. `DisposeAsync` cancels any running exchange. |
| Tier 4 - `PulseAudioOutput` use-after-free between Write and Stop | fixed | `Platforms/Net/PulseAudioOutput.cs` | `Write` and `Flush` now hold the same gate as `Stop` while they use the handle. `pa_simple` isn't thread-safe anyway. `Stop` waits for at most one blocked write, a fraction of the 150 ms buffer. |
| Tier 4 - `BinaryPlistReader` exponential fan-out | fixed | `Protocol/Plist/BinaryPlistReader.cs` | Work budget of `8 x input length + 4096` units. Every object read, container slot and data byte copied costs units, and running out throws `FormatException`. Strings are cached per object index, so a shared string is decoded (and charged) once. Without the cache, one string referenced N times copied N times (linear amplification). A plist with unshared containers, which is what CoreFoundation writes, stays well inside the budget. |

## 2. Release notes

#### AirPlay

- type=fix: **A malformed stream announcement can no longer crash an app running `IAirPlayReceiver`.** An ANNOUNCE with a sample rate or channel count of zero (e.g. `L16/0/2`), or an out-of-range ALAC configuration, followed by SETUP threw on the receiver's playout thread and ended the process. Any host on the network could do it, with no password by default. The receiver now checks the format and answers 415: ALAC or L16, mono or stereo, 8-192 kHz, ALAC frames up to 4096.
- type=fix: **The receiver can no longer be pushed out of memory by connections that stall.** A request's `Content-Length` (up to 16 MB) was allocated before any of the body arrived, even before the password check, and there was no connection limit or timeout. A few dozen stalled connections could pin a gigabyte. Bodies now grow only as data arrives and are capped at 4 MB (64 KB before a sender authenticates when a password is set). The receiver serves at most 16 connections, closes connections with no playing session after 60 s idle, and allows 30 s per request. The sender's DACP remote-control server has the same protection.
- type=fix: **A sender that sends SETUP twice on one connection no longer leaks a stream.** The first stream's sockets, playout thread and audio output stayed open. The previous session now ends first (`SessionEnded`, then `SessionStarted`). A stream that fails to set up no longer leaks its audio output, and the sender gets an RTSP error instead of a dropped connection.
- type=fix: **Received audio no longer glitches while lost packets are retransmitted.** Retransmitted packets were decrypted and decoded on a second thread at the same time as live ones, through a shared ALAC decoder and AES instance. Decoding is now serialized.
- type=fix: **The receiver and the DACP server keep accepting connections after one goes wrong.** One client that disconnected during setup ended the accept loop for good, and the receiver stopped answering until it was restarted.
- type=fix: **Cancelling an AirPlay call no longer breaks the rest of the session.** RTSP responses were matched to requests by order. A cancelled request left its response behind for the next request to read, and on AirPlay 2 a cancel in the middle of an encrypted frame broke every later request. A request now completes in the background when its caller cancels, and responses are matched by CSeq.
- type=fix platform=Linux: **Stopping the receiver while audio is playing no longer risks a crash.** `Stop` could free the PulseAudio stream while a write was still using it.
- type=fix: **A crafted binary plist can no longer hang or exhaust memory.** Objects that referenced each other repeatedly expanded exponentially (2^40 reads from a few hundred bytes). Reading now has a work budget proportional to the input, and a string shared by many references is decoded once.

## 3. Docs changes

- `src/content/docs/client/airplay/index.mdx`, **Receiving** section, after the `host.Name` sentence: add a short
  "Limits" paragraph. The receiver accepts ALAC or L16, mono or stereo, 8-192 kHz, and refuses anything else with
  415. It serves up to 16 connections and closes one with no playing session after 60 s idle. Request bodies
  (artwork) are capped at 4 MB, or 64 KB before the sender authenticates when `Password` is set. A second SETUP from
  the same sender replaces its own session (`SessionEnded` then `SessionStarted`).
- No API changes. The new knobs (`RtspConnection.MaxBodyBytes` / timeouts, `RtspClient.ExchangeTimeout`) are internal.

## 4. Build / test results

- `dotnet build src/Shiny.AirPlay/Shiny.AirPlay.csproj -p:EnableWindowsTargeting=true --no-incremental`: builds
  net11.0, -android, -ios, -maccatalyst, -macos and -windows10.0.19041.0 with 0 errors and 0 warnings from
  Shiny.AirPlay. The 12 warnings all come from Shiny.Core (CA1416 / nullable), as before.
- `dotnet test tests/Shiny.AirPlay.Tests`: 179 passed, 0 failed, run 4 times. The 32 new `HardeningTests` cover SDP
  range checks, the Content-Length cap, incremental body reads, idle/message timeouts, CSeq matching (unit tests and
  a real loopback cancel-then-send), the plist fan-out and shared-string budget, a receiver refusing `L16/0/2` and
  still serving, a second SETUP ending the first session, and the connection cap refusing and then recovering.
  The existing loopback sender-to-receiver tests (RAOP, RSA/AES, digest password) still pass.
- Not verified on hardware: the PulseAudio change (Linux only, lock-only change) and real AirPlay 2 devices with
  the new `RtspClient` exchange model.
