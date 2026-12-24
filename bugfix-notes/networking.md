# Bug-fix round 2 - networking (Discovery, Wi-Fi, VPN)

Base: `c79a626a`. (The worktree branch was created at `ab3899f5`; it was reset to `c79a626a` before any change, as the brief requires.)

## Items

| scan item | status | files | what changed |
|---|---|---|---|
| high - legacy unicast reply with no on-link check (`ManagedPublication.cs:278-285`) | fixed (unreleased, no note) | `Managed/Mdns/ManagedPublication.cs` | A query from a port other than 5353 (the only kind that gets a unicast §6.7 reply) is now ignored unless `LocalNetworkGuard.IsOnLocalNetwork(from.Address)` - the same gate SSDP and WS-Discovery use. Queries from 5353 still get a multicast answer only (never unicast), so §6.7 replies only ever go to on-link legacy-port queriers. New `AcceptsQueryFrom(from, isOnLink)` is unit-tested. |
| medium - PTR goodbye leaves SRV/TXT (and their hosts' addresses) cached (`MdnsBrowseSession.cs:266-271`) | fixed | `Managed/Mdns/MdnsBrowseSession.cs` | A PTR goodbye now removes the instance's SRV/TXT like PTR expiry does. `Sweep` also drops addresses of hosts no SRV targets any more (after one resolve-window grace, bounded by `MaxPendingHosts`), so goodbye/re-add floods no longer grow the cache. The cache growth is unreleased; the stale port/TXT on a PTR-only return already happened in 7.3.2, so that part gets a note. |
| low - known-but-unjoined arrival interface gets no answer (`ManagedPublication.cs:290-294`, `MulticastSocketSet.cs:522-523`) | fixed (unreleased, no note) | `Managed/Multicast/MulticastSocketSet.cs` | New `SelectInterfaces`: when the requested interface matches no v4 or v6 membership, the answer goes out on every joined interface (as with index 0). Unit-tested. |
| low - A/AAAA arriving before the SRV is dropped (`MdnsBrowseSession.cs:242-254`) | fixed (unreleased, no note) | `Managed/Mdns/MdnsBrowseSession.cs` | Address records for a host no SRV targets yet are kept for `ResolveTimeout`, at most `MaxPendingHosts` (32) such hosts at a time; an SRV arriving later adopts them. Keeps the bound the round-1 fix wanted. |
| low - host-record goodbye races a publication that is just claiming (`ManagedPublication.cs:441-448`) | fixed (unreleased, no note) | `Managed/Mdns/ManagedPublication.cs`, `Managed/Mdns/MdnsMulticastClient.cs` | Whether address goodbyes are included is now decided as each goodbye is built (`!client.HasHostRecordUsers`), and the payload builder runs under the socket set's send lock. So a publication that claims after we released either is counted (no address goodbye), or its announcement queues behind our goodbye and wins. The two goodbye copies may now differ, which is harmless. |
| low - Linux hotspot `Start` treats AddAndActivate's reply as "up" (`LinuxWifiHotspot.cs:40-62`) | fixed | `src/Shiny.Net.Wifi.Linux/LinuxWifiHotspot.cs`, `NetworkManager/NmClient.cs`, `NetworkManager/NmConstants.cs` | `Start` polls the active connection's `State` until activated (30 s timeout); deactivating/deactivated/removed throws `WifiException` and a timeout deactivates and throws. The IPv4 address is read only after activation. The session now watches NetworkManager (PropertiesChanged, coalesced, resubscribing with backoff when the bus drops, D-Bus rule 3 respected via the existing `NmClient.Watch`) and ends itself (`IsRunning` false, `Changed(null)`) when NM takes the AP down. |

No extras found.

Probe-conflict code (`ProbeConflict.cs`, `Probe()`) is untouched; the 6adb26a5 probe tests (`ProbeConflictTests`, 7 tests) pass.

## Release notes

#### Discovery
- type=fix platform=Windows|Linux|macOS: A managed mDNS browse kept a service's old port and TXT records after it said goodbye, so a service that came back within the records' lifetime was reported again with its stale details. A goodbye now clears them.

#### Wi-Fi
- type=fix platform=Linux: The Linux hotspot's `Start` returned a running session as soon as NetworkManager accepted the request, even when the access point then failed to come up (an adapter without AP mode, a driver or polkit failure) and with no address. `Start` now waits for NetworkManager to report the access point active and throws `WifiException` if it fails, and a session whose access point NetworkManager later tears down ends (`IsRunning` false, `Changed` raised with null).

## Docs changes

- `src/content/docs/client/wifi/` (hotspot page / section covering Linux): add that `Start` on Linux waits until NetworkManager reports the access point activated (up to 30 s) and throws `WifiException` when it fails to come up, and that a session whose AP NetworkManager tears down ends on its own (`IsRunning` false, `IWifiHotspot.Changed` with null).
- `src/content/docs/client/discovery/` (managed mDNS publishing): if the page mentions legacy unicast (port != 5353) answers, add that off-link sources get no answer (RFC 6762 §11, same as SSDP/WS-Discovery). Optional: a query tagged with an unjoined interface is answered on every interface.

## Build / test

- `dotnet build src/Shiny.Net.Discovery/Shiny.Net.Discovery.csproj --no-incremental` (all TFMs: net11.0, windows, android, ios, maccatalyst, macos, tvos) - succeeded, no warnings from Shiny.Net.Discovery (the only warnings are pre-existing CA1416/CS86xx in Shiny.Core).
- `dotnet build src/Shiny.Net.Wifi.Linux/Shiny.Net.Wifi.Linux.csproj` - succeeded, no warnings.
- `dotnet test tests/Shiny.Net.Discovery.Tests` - Passed 246/246 (new: PTR goodbye cleanup, early addresses, pending-host bound, orphan host expiry, off-link legacy query, host-record users recheck, interface fallback x2).
- `dotnet test tests/Shiny.Net.Wifi.Tests` - Passed 117/117 (new: `LinuxHotspotActivationTests`).
- Not run against a real NetworkManager bus or a real mDNS link (no Linux host here). The hotspot activation wait and teardown monitor need a hardware check (a Pi plus a dongle without AP mode would cover the failure path).
