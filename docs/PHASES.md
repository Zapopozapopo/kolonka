# Phases (one Claude session each) — AirPlay 2 only

Scope: AirPlay 2 receivers only (target: HomePod mini). No AirPlay 1 / legacy RAOP-only support, no fallback path. Receivers that advertise `_airplay._tcp` with transient pairing are supported.

Libraries planned: NAudio (WASAPI loopback), Makaretu.Dns or Zeroconf (mDNS, no Bonjour dependency), BouncyCastle (SRP, Ed25519, X25519, ChaCha20-Poly1305), a plist library (e.g. plist-cil, MIT), a small managed ALAC encoder (uncompressed ALAC frames are valid).

0. **Recon** — DONE (see `docs/RECON.md`, scaffold committed).
1. **Discovery**: mDNS browse `_airplay._tcp`; parse TXT (`features`, `flags`, `model`, `pk`, `deviceid`, `pi`, `gid`); filter to AirPlay 2 capable devices (transient pairing bit 48, audio features). Console tool lists devices.
2. **Audio capture and encoding**: WASAPI loopback of chosen render device, resample to 44.1 kHz/16-bit stereo, 352-sample frames, ALAC (AAC-ELD as optional later), ring buffer, silence detection.
3. **AirPlay 2 control channel + pairing**: RTSP-over-HTTP style requests on TCP 7000, `/info`, HAP transient pair-setup (SRP-3072, PIN 3939), pair-verify (X25519/Ed25519), ChaCha20-Poly1305 encrypted framing, shared session keys. Optional persistent pairing stored via DPAPI.
4. **AirPlay 2 streaming**: SETUP with binary plist (event + data channels), RECORD, RTP audio with ChaCha20-Poly1305, timing (NTP/PTP as the HomePod requires), realtime stream type, buffering/retransmit, SET_PARAMETER volume, TEARDOWN. First audible audio on the HomePod. Highest risk; test on real hardware.
5. **Multi-room and sync**: several AirPlay 2 receivers, shared clock/group, per-device volume and latency offset, reconnect on drop.
6. **Tray UI** (WPF): device toggles, per-device volume, source device picker, autostart, status, log viewer, settings JSON.
7. **Hardening and packaging**: sleep/resume, network change, device hot-plug, CPU, single-file publish, installer, GitHub Actions CI, README/CONTRIBUTING.
8. **Manual testing with owner**: `docs/MANUAL-TEST.md` checklist (HomePod mini playback, gaps, latency, multi-room drift 1 h, sleep/resume, volume sync, reconnect, autostart, CPU/memory). Fix findings in follow-ups.
