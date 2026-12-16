# Phase 1 handoff: Discovery

## What exists
- `src/Kolonka.Core/Discovery/`
  - `AirPlayFeatures.cs`: `AirPlayFeatureBits` (bit constants), `AirPlayStatusFlags`, `AirPlayTxtParser` (`TryParseFeatures("lo,hi")` to `ulong`, `TryParseFlags` hex/decimal).
  - `AirPlayDevice.cs`: immutable record built by `AirPlayDevice.FromTxt(name, host, port, addresses, txt)`.
  - `IDeviceDiscovery.cs` + `MdnsDeviceDiscovery.cs`: mDNS browser for `_airplay._tcp` using **Makaretu.Dns.Multicast 0.27.0 (MIT)**, no Bonjour needed.
- `src/Kolonka.Cli`: `kolonka list [--timeout s] [--all] [--no-addr]` (`--no-addr` hides names/IPs so output is pasteable). Default filters to AirPlay 2 audio receivers.
- `tests/Kolonka.Tests/DiscoveryTests.cs`: 21 tests (parsing, capability checks) using an anonymised HomePod mini fixture.

## Public API
```csharp
interface IDeviceDiscovery : IDisposable {
  event EventHandler<AirPlayDevice>? DeviceAdded, DeviceUpdated, DeviceRemoved;
  IReadOnlyCollection<AirPlayDevice> Devices { get; }
  void Start(); void Stop();
  Task<IReadOnlyList<AirPlayDevice>> DiscoverAsync(TimeSpan timeout, CancellationToken ct = default);
}
```
`AirPlayDevice`: `Name, HostName, Port, IPv4Addresses, IPv6Addresses, PreferredAddress (v4 first, link-local v4 last), Txt, Features (ulong), Flags, Model, DeviceId, PublicKey (pk), PairingId (pi), GroupId, SourceVersion, OsVersion, AccessControl (acl)`.
Capabilities: `SupportsAudio` (bit 9), `SupportsBufferedAudio` (40), `SupportsPtp` (41), `SupportsHomeKitPairing` (46), `SupportsSystemPairing` (47), `SupportsTransientPairing` (48), `RequiresPin` (flags 0x8), `RequiresPassword` (0x80), `RequiresOneTimePairing` (0x200), `HasAccessControl` (acl > 0), `IsAirPlay2Audio` (audio && (buffered || PTP)), `CanStreamWithoutInteraction` (AirPlay 2 audio && transient && no PIN/password/acl).

Behaviour notes: a device is published (`DeviceAdded`) only once SRV, TXT and at least one address are known; missing records are queried explicitly. `DeviceUpdated` fires when addresses or TXT change. Removal on goodbye (TTL 0) or PTR TTL expiry (swept every 10 s; PTR re-queried every 10 s). `DiscoverAsync` uses its own short-lived browser.

## Live verification
`kolonka list --all` found the owner's HomePod mini: model AudioAccessory5,1, srcvers 1005.13.2, osvers 27.2, features 0x3C356BD04A7FCA00, flags 0x4A0C04, acl 0; audio yes, buffered audio yes, PTP yes; transient pairing yes, HomeKit pairing yes, system pairing no; no PIN/password/access control; `CanStreamWithoutInteraction` = yes. 1 IPv4 and 3 IPv6 addresses.

## Open issues
- Feature-bit names/positions come from the public community-documented AirPlay feature list and the RECON values; bits 19-22 (audio formats) are named but not interpreted yet.
- IPv6 link-local addresses carry no scope id; phase 3 should use IPv4 (preferred) or add the scope from the receiving interface.
- No `_raop._tcp` browsing (out of scope). Multi-NIC / VPN adapters not specially handled; Makaretu listens on all interfaces.
- `DeviceUpdated` is based on a signature of name/host/port/addresses/TXT; flapping IPv6 privacy addresses may cause extra updates.
- Makaretu is an older package (0.27.0, 2020); if it gets in the way (e.g. .NET 8 quirks), Zeroconf (MIT) is the fallback.
- docs/RECON.md had an uncommitted edit by another session at commit time; it was left out of the Phase 1 commit.
