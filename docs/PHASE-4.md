# Phase 4 handoff: AirPlay 2 realtime streaming

**Result: `kolonka play --tone` streams to the owner's HomePod mini (OS 27.2). SETUP (session), RECORD, SETUP (stream), FLUSH, SET_PARAMETER volume, feedback keep-alive, sync packets, timing replies and TEARDOWN are all accepted (every request 200), ~125 encrypted RTP packets/s flow without errors.** Whether the sound is actually audible could NOT be verified by the session (no ears): the owner must confirm. The tone ran at 12 % volume (-26.4 dB).

## What exists (src/Kolonka.Core/Streaming)
- `AirPlay2Streamer.StartAsync(device, StreamerOptions?, log?, ct)` -> connected, paired, set up and recording session. `SendFrame(encodedFrame)` sends one 352-sample frame (call at real-time pace, ~125 per second); `SetVolumeAsync(0..1)` (mapped to -30..0 dB, 0 = -144 mute); `StopAsync()`/`DisposeAsync()` (TEARDOWN and cleanup). Counters: `PacketsSent, SyncSent, TimingRequests, RetransmitRequests, RetransmitsSent, EventMessages, FeedbackOk`, `Failure` (set when the control connection dies or feedback fails 3x).
- `StreamerOptions`: `LatencySeconds` (default 2.0, applied through sync packets), `Volume`, `AudioFormat`/`CompressionType` (default ALAC 0x40000/ct 2; `--pcm` = 0x800/ct 1, not in the HomePod's supported mask), `TimingProtocol` ("NTP"), `UseEventChannel`.
- `Packets.cs`: `Ntp`, `TimingPacket` (32-byte NTP-style, 0xD2 request / 0xD3 reply), `ControlPackets` (sync 0xD4, retransmit request 0xD5 / response 0xD6), `AudioPacketBuilder` (RTP + ChaCha20-Poly1305).
- CLI: `kolonka play [name|any] [--tone|--loopback] [--volume 0..1] [--seconds N] [--latency s] [--freq Hz] [--pcm] [--no-events] [-v]` (volume defaults to 12 %; `--loopback` streams WASAPI system audio through the Phase 2 pipeline). Debug env knobs: `KOLONKA_OMIT`, `KOLONKA_SETINT`, `KOLONKA_SETSTR` (edit the stream SETUP dict), `KOLONKA_FULL1` (send the bigger session SETUP dict), `KOLONKA_NORECORD`, `KOLONKA_DELAY`, `KOLONKA_DUMP=<dir>` (write SETUP plists).
- Tests (tests/Kolonka.Tests/StreamingTests.cs): packet layout, nonce counter, independent ChaCha20-Poly1305 check, AAD tamper detection, timing packet encode/decode/reply, NTP conversion, sync layout, retransmit, volume mapping; 74 tests total pass.

## Protocol that works (HomePod mini, OS 27.2, transient pairing, no FairPlay)
1. Phase 3: `GET /info`, transient pair-setup, encrypted channel.
2. `SETUP rtsp://<local ipv4>/<session id>` with a binary plist: `deviceID`, `sessionUUID`, `timingPort` (our UDP timing port), `timingProtocol: "NTP"` (minimal four keys; a bigger dict with name/model/osVersion is also accepted). Reply: `eventPort` and `skipRecord`.
3. Event channel: TCP to `eventPort`, HAP framing with `HKDF-SHA512(K, salt "Events-Salt", ...)`; our write key uses label `Events-Read-Encryption-Key`, read key `Events-Write-Encryption-Key` (labels are the receiver's). The HomePod sent no events in short tests; we reply 200 to anything it sends.
4. The HomePod then sends NTP-style timing requests (type 0xD2) to our timing port, a few at once and then every few seconds; we reply 0xD3 (reference = request's send time, received = send = now). The sender is the NTP master.
5. `RECORD` (no body, no extra headers), **before the stream SETUP**.
6. `SETUP` stream: `streams[0] = {audioFormat 0x40000 (ALAC 44100/16/2), audioMode default, controlPort, ct 2, isMedia, latencyMax, latencyMin 11025, shk (32 bytes), spf 352, sr 44100, type 96 (0x60), supportsDynamicStreamID false, streamConnectionID}`. Reply: `dataPort`, `controlPort`, `type`, `arrivalToRenderLatencyMs` (70). `shk` = first 32 bytes of the pairing shared secret (as OwnTone/pyatv do; random bytes were only tried before the socket fix).
7. `FLUSH` with `RTP-Info: seq=..;rtptime=..`, then `SET_PARAMETER` `text/parameters` `volume: -26.400000`.
8. RTP to `dataPort` over UDP: 12-byte header (0x80, 0x60 or 0xE0 on the first packet, seq, ts, ssrc = session id) + ChaCha20-Poly1305 ciphertext + 16-byte tag + 8-byte nonce counter (LE, starts at 0; AEAD nonce = 4 zero bytes + these 8), AAD = header bytes 4..11. Payload = ALAC frame (Phase 2 verbatim encoder, 1412 bytes).
9. Sync packet to the HomePod control port once per second (first has 0x90): `rtp_now - latency`, NTP now, `rtp_now`. Retransmit requests (0xD5) on our control socket are answered from a 1024-packet backlog (never requested in tests).
10. `POST /feedback` every 2 s (200 OK; body has an empty `streams` list), `TEARDOWN` with `Session` header.

## Findings / the traps
- **The 400 Bad Request on the stream SETUP was caused by our own UDP sockets**: the TCP local endpoint is an IPv4-mapped IPv6 address, so `UdpClient(0, InterNetworkV6)` produced an IPv6-only socket that never received the HomePod's IPv4 timing probes, and the HomePod refuses the stream SETUP until its timing probes are answered. Use IPv4 sockets for IPv4 receivers (and the plain IPv4 address in the `rtsp://` URI). Plist content did not matter (tried type 96/103, PCM, omitted fields, minimal and full session dict, RECORD ordering).
- No FairPlay needed: transient pairing + the shared secret as audio key is enough.
- HomePod OS 27 breaks AirPlay 1/RAOP senders (Rogue Amoeba, Roon, nightdrive reports); AirPlay 2 with pairing is the working path. Consistent with TuneBlade's failure (not proven by capture).
- PTP: HomePod advertises PTP but accepted NTP timing. Not implemented; if a later OS drops NTP, PTP (UDP 319/320, `timingPeerInfo`, `SETPEERS`) is the next step.
- `/info` `supportedFormats.audioStream = 0x1450000` = bits 16 (PCM 48k/24/1), 18 (ALAC 44.1k/16/2), 22 (AAC-LC 44.1k), 24 (AAC-ELD 44.1k); PCM 44.1k/16/2 (0x800) is not in it, so ALAC is the right choice (Phase 3's bit reading was off).

## Verified vs. not verified
- Verified live: all RTSP requests 200, timing probes answered, feedback 200, ~1000 packets in 8 s, `--loopback` runs through the same path, TEARDOWN clean, no retransmit requests.
- NOT verified: that sound is audible / glitch free / in sync at the chosen latency. Owner listening test: `dotnet run --project src/Kolonka.Cli -- play --tone --volume 0.12 --seconds 8`, then `-- play --loopback` while playing music.

## Follow-up (owner heard the tone): open issues
**Fixed**
- Reconnect: `ResilientStreamer` (Core/Streaming) wraps `AirPlay2Streamer`, detects a dead control connection (feedback failure, ~2 s), re-pairs/SETUP/RECORDs with exponential backoff (0.5 s .. 15 s), keeps the volume, drops frames while down (`Reconnects`, `DroppedWhileDown`, `StateChanged`). Live test (`play --tone --drop-at 4`, which kills the control TCP): reconnected within ~3 s, ~150 frames dropped, stream resumed.
- Input gaps: `AirPlay2Streamer.SendFrame` moves the RTP timeline to the wall clock when the caller stalled more than 250 ms (`Timeline.Resync`, `GapsSkipped`), so audio after a pause is not scheduled in the past. Live test (`--pause-at 4 --pause-for 3`): one gap skipped, no errors. Unit tested including uint wrap.
- Loopback re-verified (8 s): one real retransmit request arrived and was handled, no errors.
- Firewall: `scripts/allow-firewall.ps1 -Exe <path>` (needs Administrator; the installer in Phase 7 should run it). Not executed here.
- 75 tests pass. Test knobs: `play --pause-at S --pause-for S --drop-at S`.

**Remaining**
- Event channel only replies 200; no metadata/progress `SET_PARAMETER` (not needed for audio).
- Multi-room / shared clock is Phase 5; PTP not implemented (NTP accepted).
- Not heard by the session: the owner should listen for a click or short silence after a `--pause-at` gap and for a ~2-3 s dropout then resumption in `--drop-at`; also whether `--loopback` music has dropouts.
- Uncompressed ALAC is ~1.4 Mbit/s per receiver; fine on LAN.
- CLAUDE.md status line not updated in this follow-up (a peer session asked; left for the owner/lead session).
