# Recon (phase 0)

## Target receiver (anonymised: no IP, MAC, name, ids)
HomePod mini, model `AudioAccessory5,1`, software `srcvers 1005.13.2`, OS `27.2`. Advertises both `_raop._tcp` and `_airplay._tcp` on TCP 7000, same LAN as the PC (IPv4 + IPv6).

Key TXT values:
- `features` = `0x4A7FCA00,0x3C356BD0` (= `ft`), `flags`/`sf` = `0x4a0c04`, `protovers 1.1`
- RAOP: `cn=0,1,2,3` (PCM, ALAC, AAC, AAC-ELD), `et=0,3,5` (no encryption, FairPlay, FairPlay-SAPv2.5), `tp=UDP`, `md=0,1,2`, `da=true`
- `acl=0`: no access control / no PIN or password, matches the owner's "no PIN" statement.
- High feature word has bit 48 set: **transient pairing supported** (HAP pair-setup with fixed PIN 3939, no user interaction).

## Conclusions
- AirPlay 1 style RAOP without pairing is **not enough** for HomePod: it is an AirPlay 2 device. Phases 4 (HAP transient pairing) and 5 (AirPlay 2 streaming) are on the critical path, not optional.
- Likely reason TuneBlade 1.8 fails: it only implements the legacy RAOP/FairPlay-less flow; current HomePod firmware (OS 27) requires AirPlay 2 pairing. Not yet confirmed with a packet capture.
- Decision (owner): support AirPlay 2 only; no RAOP/AirPlay 1 path. See `docs/PHASES.md`.

## Owner note on TuneBlade settings
The only non-default TuneBlade setting the owner changed was "lowest delay possible" (everything else default). Tested: with the delay back at default, TuneBlade still cannot establish a connection to the HomePod (it worked a few months ago), so the delay hypothesis is ruled out. The failure is at connection setup, which fits an AirPlay 2 pairing/handshake change after a HomePod OS update (now OS 27.2). Kolonka should default to a conservative buffer (about 2 s) and expose latency as a setting.

## Still to do in recon
- Optional: capture iPhone-to-HomePod traffic (Wireshark on the PC cannot see it unless the PC is on the path; consider mirroring the PC's own TuneBlade attempt only) to compare handshakes.
- Look at TuneBlade logs/config for its error message.

Scan tool: python + `zeroconf` (the script was removed in Phase 7 because that package is LGPL; use `kolonka list`). On this PC `uv` needs `UV_PYTHON_INSTALL_DIR=C:\uvpy` because the default Roaming location failed with a link error.
