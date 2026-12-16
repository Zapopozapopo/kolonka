# Credits and licence audit

Audit date: 2026-11-09 (Phase 7). Kolonka is MIT licensed. Rule: shipped dependencies must be MIT / Apache-2.0 / BSD; GPL/LGPL code is never copied or linked.
The text that ships with the binaries is `THIRD-PARTY-NOTICES.txt` (repo root); keep it in sync with the tables below when dependencies change.

## 1. Shipped dependencies (all verified permissive)

Direct references (see the `.csproj` files) and what pulls in the rest (`dotnet list package --include-transitive`).

| Component | Version | Licence | Used for | How verified |
|---|---|---|---|---|
| .NET 8 runtime, BCL, WPF, Windows Forms (bundled by the self-contained publish) | 8.0.x | MIT | runtime, UI, `NotifyIcon`, `ChaCha20Poly1305` | dotnet/runtime, dotnet/wpf, dotnet/winforms repos |
| NAudio.Wasapi, NAudio.Core | 2.2.1 | MIT | WASAPI loopback capture, device enumeration (Kolonka.Audio) | NuGet `license` expression |
| BouncyCastle.Cryptography | 2.7.0 | MIT | SRP-3072 group constants, X25519, Ed25519 (Kolonka.Core) | NuGet `license` expression |
| Makaretu.Dns.Multicast | 0.27.0 | MIT | mDNS browsing, no Bonjour needed (Kolonka.Core) | upstream `LICENSE` (richardschneider/net-mdns) |
| Makaretu.Dns (transitive) | 2.0.1 | MIT | DNS records | upstream `LICENSE` (richardschneider/net-dns) |
| CommunityToolkit.Mvvm | 8.3.2 | MIT | view-model plumbing (Kolonka.AppCore) | NuGet `license` expression |
| Tmds.LibC (transitive of Makaretu) | 0.2.0 | MIT | Linux-only interop, unused on Windows | NuGet `license` expression |
| IPNetwork2 (transitive of Makaretu) | 2.1.2 | BSD-2-Clause | IP range maths | upstream `LICENSE` |
| SimpleBase (transitive of Makaretu) | 1.3.1 | Apache-2.0 | base encodings | upstream `LICENSE.txt` |
| Common.Logging, Common.Logging.Core (transitive of Makaretu) | 3.4.1 | Apache-2.0 | logging facade | upstream `license.txt` (the NuGet metadata has no licence field) |
| Microsoft `System.*` 4.3.0 / `NETStandard.Library` 1.6.1 / `runtime.native.*` stubs (transitive of Makaretu) | 1.x / 4.3.0 | MIT | .NET Standard 1.x reference packages | Microsoft packages; on .NET 8 they resolve to the in-box framework |

Test-only (not shipped): xunit 2.5.3 (Apache-2.0), Microsoft.NET.Test.Sdk 17.8.0 (MIT), coverlet.collector 6.0.0 (MIT), xunit.runner.visualstudio 2.5.3 (Apache-2.0).
Build-time tool (not part of the source, not redistributed as source): Inno Setup 6 (installer compiler; its licence allows distributing the generated setup programs). Install with `winget install JRSoftware.InnoSetup`.

Open point: licences of the three transitive packages whose NuGet metadata carries no SPDX expression (Common.Logging, Makaretu.*) were confirmed from the upstream repositories' licence files over the network on the audit date, not from the packages. Re-check when updating Makaretu.

## 2. Code written from scratch (no third-party source copied)
SRP-6a, HKDF use, TLV8, binary plist reader/writer, HAP framing, RTSP client, AirPlay 2 session/stream setup, NTP-style timing responder, RTP + ChaCha20-Poly1305 packetiser, retransmit, shared timeline / multi-room group, mDNS record interpretation, WASAPI source supervisor, resampler (textbook Catmull-Rom), uncompressed ("verbatim") ALAC encoder, WPF tray UI, settings, installer script.
The icon (`assets/kolonka.ico`, `scripts/make-icon.ps1`) and the tray glyph (`IconFactory.cs`) are drawn from scratch: a plain speaker with sound waves. No Apple, AirPlay or TuneBlade artwork.

## 3. Referenced for understanding only (nothing copied)
- Unofficial AirPlay / AirPlay 2 protocol documentation maintained by the community (feature bits, status flags, TXT fields, the sender request sequence). Constants were cross-checked against a real HomePod mini's advertisement.
- pyatv (MIT) protocol implementation and documentation: SETUP fields, RTP header, sync / timing / retransmit packet layouts, feedback, HAP pairing flow.
- OwnTone `airplay.c` (GPL-2.0+): request order SETUP session, RECORD, SETUP stream; `shk` = pairing secret; format table. Read for understanding, no code, comments or structure copied.
- shairport-sync (MIT-style licence with GPL-licensed parts): consulted for general concepts at most; no code used.
- Apple's published ALAC format description / open-source release (Apache-2.0): bitstream element layout, magic cookie fields (used to write the verbatim encoder and the test reference decoder independently).
- Apple's public binary property list format description; RFC 5054 and RFC 2945 (SRP), RFC 5869 (HKDF), RFC 8439 (ChaCha20-Poly1305), RFC 8032 (Ed25519), RFC 7748 (X25519).
- Public user reports (Rogue Amoeba, Roon and community forums) that HomePod OS 27 broke AirPlay 1 / RAOP senders; this is why Kolonka is AirPlay 2 only.
- TuneBlade (closed source) was only observed as a running program for behaviour; no code, strings or assets used (CLAUDE.md clean-room rule).
- Wireshark was used locally to look at traffic; captures are never committed (`captures/`, `*.pcap*` are gitignored).

## 4. Removed during the audit
- `tools/mdns_scan.py` (a recon helper depending on the Python `zeroconf` package, LGPL-2.1) was deleted; `kolonka list` replaces it.

## 5. Trademarks
Apple, AirPlay, HomePod, Mac and macOS are trademarks of Apple Inc. Kolonka is an independent project, not affiliated with, authorised or endorsed by Apple. No Apple logos, AirPlay logos or artwork are used. "AirPlay 2" appears only to describe protocol compatibility.
