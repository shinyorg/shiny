# Networking bug-fix round (Discovery, Wi-Fi, VPN)

## Items

| Scan item | Status | Files | What changed / why skipped |
|---|---|---|---|
| T3 `ManagedPublication` goodbyes for names never owned / shared host records | fixed | `Managed/Mdns/ManagedPublication.cs`, `MdnsMulticastClient.cs` | Goodbye only once probing won the name (`claimed`); host A/AAAA goodbyes only from the last publication on the client (`AddHostRecordUser`/`ReleaseHostRecordUser`). |
| T3 `AbstractWifiManager.WaitForAddress` ignores SSID | fixed | `AbstractWifiManager.cs`, `Windows/WindowsWifiManager.cs` | Waits for the requested SSID *and* an address (`IsJoinedTo`); a withheld (null) SSID still counts. New protected overload `WaitForAddress(string? expectedSsid, string displayName, …)` (additive); Windows `Connect(id)` passes null because a profile name can differ from its SSID. |
| T3 `MdnsBrowseSession` cache unbounded / caches every A/AAAA / rebuilds on every packet | fixed | `Managed/Mdns/MdnsBrowseSession.cs` | Records applied PTR → SRV/TXT → A/AAAA; SRV/TXT kept only for tracked instances, addresses only for tracked SRV targets; caps of 1024 instances and 32 addresses per host; `Emit` only rebuilds instances a packet/expiry touched (plus those waiting on a deadline or hold). |
| T3 Linux Wi-Fi never recovers from NM / D-Bus restart | fixed | `Wifi.Linux/NetworkManager/NmClient.cs`, `LinuxWifiManager.cs` | Connect under a lock (no racing/leaked connections), forget the connection + device path on disconnect; watch loop re-subscribes with backoff after the bus drops (same design as `LinuxVpnManager`); `NameOwnerChanged` for NetworkManager drops the cached device path and re-reads; a failed read also drops the device path. |
| T4 Linux Wi-Fi `Disconnect` stale active path | fixed | `LinuxWifiManager.cs` | Removed the cached `activeConnectionPath`; always reads the device's current `ActiveConnection`; "already gone" errors ignored, others wrapped in `WifiPermissionException`. |
| T4 Linux hotspot `Stop` raw D-Bus error | fixed | `LinuxWifiHotspot.cs` | "already gone" (`ConnectionNotActive` / `UnknownObject`) counts as stopped; other failures throw `WifiException` and leave the session running; `DisposeAsync` logs instead of throwing; `onEnded` fires once. |
| T4 Apple mDNS Found/Lost not counted per interface | fixed | `Platforms/Apple/AppleMdnsManager.cs` | Per-name sighting count: Found on first sighting, Lost only when the last interface removes it. |
| T4 Android NSD `InetAddress.HostName` blocking reverse DNS | fixed | `Platforms/Android/AndroidMdnsManager.cs` | Reads the name from `InetAddress.toString()` ("name/literal", never looks up) and falls back to `HostAddress`. |
| T4 Apple IPv6 scope id dropped | fixed | `Internals/SockaddrParser.cs` (new), `Platforms/Apple/AppleExtensions.cs` | `sockaddr_in6.sin6_scope_id` read into `IPAddress.ScopeId`; parser moved to a shared file so it is unit tested. |
| T4 No unicast reply for legacy port queries (RFC 6762 §6.7) | fixed | `ManagedPublication.cs` | Query from a port ≠ 5353 → unicast answer to the source: id + question echoed, TTL ≤ 10 s, no cache-flush bit, non-answer records in Additionals. |
| T4 `MulticastSocketSet` uncaught `ObjectDisposedException` | fixed | `Managed/Multicast/MulticastSocketSet.cs` | `sendLock` no longer disposed (sends racing `Dispose` hit ODE on Wait/Release); sends after dispose return; `TrySetOutboundV4/V6` catch ODE. |
| T4 NetworkManager signals not coalesced | fixed | `LinuxWifiManager.cs`, `Vpn.Linux/LinuxVpnManager.cs` | Bursts of `PropertiesChanged` gathered into one re-read 150 ms later (flag cleared before the read so nothing is missed). VPN's `VpnStateChanged` is still immediate. |
| T4 A/AAAA answers include addresses from every interface (RFC 6762 §15) | fixed | `MulticastSocketSet.cs`, `MdnsMulticastClient.cs`, `ManagedPublication.cs` | Receive path now passes the interface index; answers go out on the receiving interface carrying only its addresses; announcements/goodbyes are built per interface. With the receiving interface unknown (index 0) the answer goes out on every interface, each with its own addresses; an interface with nothing to advertise falls back to all local addresses. |
| Unverified: Android `ACTION_VPN_MANAGER_EVENT` delivery | skipped | – | My recollection of AOSP `Vpn.java` is that the event is delivered with `startService` (an explicit intent to the provisioning app), so the dynamically registered `BroadcastReceiver` likely never fires. Not confident enough without a device, and the fix is structural (a manifest-declared Service). The `NetworkCallback` still reports connect/disconnect; only the failure *reason* would be missing. Needs a device check. |
| Unverified: Windows `WlanConnect` with `BSS_TYPE_ANY` | skipped | – | Docs say the BSS type "must be the same as the one in the profile" when a profile is given; `dot11_BSS_type_any` is widely used with profile-mode connects in practice and I can't verify on Windows here. Left as is. |
| Extra (CLAUDE.md D-Bus rule 1) | fixed | `Wifi.Linux/NetworkManager/NmDbusExtensions.cs` | `WriteConnectionSettings(this MessageWriter …)` wrote through a *copy* of the ref struct, so the caller's writer was left behind and the device/specific-object paths after it were written over/misaligned - Linux `Connect(WifiConnectionRequest)` and hotspot `Start` (AddAndActivateConnection[2]) messages were corrupt. Now `this ref MessageWriter`. Not verified against a real bus. Note for the lead: `Shiny.ScreenRecorder.Linux/Portal/ScreenCastPortal.cs:232,242` has the same `MessageWriter` by-value pattern (not my area, not touched). |

## Release notes

#### Network Discovery
- type=fix platform=Windows|Linux: A managed mDNS publish that failed or was cancelled before it won its name no longer sends a goodbye for that name (knocking its real owner out of every cache), and disposing one publication no longer withdraws the host addresses other publications from the same manager still advertise.
- type=fix platform=Windows|Linux: The managed mDNS browser only caches records for the instances it is tracking (with caps on instances and addresses per host) and only re-evaluates the instances a packet touched, instead of caching every A/AAAA record on the link and rebuilding every service on every packet.
- type=fix platform=Windows|Linux: The managed mDNS responder answers with the addresses of the interface the query arrived on (RFC 6762 §15) instead of every interface's addresses, and announces each interface's own addresses.
- type=fix platform=Windows|Linux: The managed mDNS responder now answers legacy queries from a port other than 5353 (`dig`, plain DNS resolvers) with a unicast reply as RFC 6762 §6.7 requires.
- type=fix: Sends racing the disposal of the shared multicast sockets (SSDP, WS-Discovery, managed mDNS) no longer throw `ObjectDisposedException`.
- type=fix platform=iOS|macOS: A Bonjour service seen on more than one interface is no longer reported Lost when it disappears from just one of them, nor Found twice when not resolving.
- type=fix platform=iOS|macOS: Link-local IPv6 addresses of resolved services now keep their scope id (`fe80::…%4`), so they can actually be connected to.
- type=fix platform=Android: Resolving a service no longer performs a blocking reverse DNS lookup to fill `HostName`; it is the address literal (NSD does not expose the SRV target).

#### Wi-Fi
- type=fix: `Connect` now waits until the device is on the requested SSID with an address, instead of returning success while still on the previous network (Linux, Windows, macOS, Android below 10).
- type=fix platform=Linux: `Changed` now survives a NetworkManager or D-Bus restart - the watch is re-added with backoff, the device is looked up again and the network re-read - and concurrent first calls no longer open (and leak) two bus connections.
- type=fix platform=Linux: `Connect(WifiConnectionRequest)` and hotspot `Start` no longer send a malformed `AddAndActivateConnection` message (the settings were written through a copy of the D-Bus message writer).
- type=fix platform=Linux: `Disconnect` deactivates whatever is active now rather than a connection remembered from the last `Connect`, and a hotspot `Stop` that NetworkManager refuses throws `WifiException` (an access point that already went down counts as stopped) instead of a raw D-Bus error.
- type=fix platform=Linux: Bursts of NetworkManager property signals are gathered into a single re-read instead of one full D-Bus read per signal.

#### VPN
- type=fix platform=Linux: Bursts of NetworkManager property signals are gathered into a single status re-read instead of one per signal.

## Docs changes needed

- `client/wifi/` (connect page / Linux section): `Connect` waits for the requested SSID *and* an address (null SSID = no permission = address only; Windows `Connect(id)` waits for an address only). Linux: `Disconnect` acts on the currently active connection; `Changed` survives NetworkManager/D-Bus restarts; hotspot `Stop` throws `WifiException` on refusal and leaves the session running, `Dispose` never throws.
- `client/discovery/` (mDNS publishing / managed responder): no goodbye for a name never won; host address records withdrawn only by the last publication; answers carry the receiving interface's addresses; legacy unicast answers for non-5353 queriers. Models table: Apple link-local IPv6 addresses carry a scope id; Android `HostName` is the address literal.

## Build / test results

- `dotnet build src/Shiny.Net.Discovery/Shiny.Net.Discovery.csproj` (net11.0, -android, -ios, -maccatalyst, -macos, -tvos): succeeded, no warnings from Discovery.
- `dotnet build src/Shiny.Net.Wifi/Shiny.Net.Wifi.csproj` (net11.0, -android, -ios, -maccatalyst, -macos): succeeded; only the pre-existing CA1416 warnings in `AndroidWifiManager.cs` lines 764-770 (untouched code).
- `dotnet build src/Shiny.Net.Wifi/Shiny.Net.Wifi.csproj -f net11.0-windows10.0.19041.0 -p:EnableWindowsTargeting=true`: succeeded.
- `dotnet build src/Shiny.Net.Wifi.Linux` and `src/Shiny.Net.Vpn.Linux`: succeeded.
- `dotnet test tests/Shiny.Net.Discovery.Tests`: 238 passed (incl. the existing `ProbeConflictTests` from 6adb26a5; new `ManagedPublicationTests`, `MdnsBrowseSessionCacheTests`, `SockaddrParserTests`).
- `dotnet test tests/Shiny.Net.Wifi.Tests`: 111 passed (new `WaitForAddressTests`, `LinuxWifiResubscribeTests`).
- `dotnet test tests/Shiny.Net.Vpn.Tests`: 35 passed.
- Not run: anything against a real D-Bus/NetworkManager, Bonjour or NSD (no hardware run).
