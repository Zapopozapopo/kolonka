# Phase 3 handoff: control channel + transient pairing

**Result: `kolonka pair-test` succeeds against the owner's HomePod mini (OS 27.2).** Transient pair-setup works first try, the encrypted channel is established, and an encrypted `GET /info` is answered. No extra headers or flags beyond those listed below were needed.

## What exists (src/Kolonka.Core)
- `Protocol/Tlv8.cs`: `Tlv8.Encode/Decode/DecodeList`, `TlvType` constants (fragmentation of values >255 bytes, separator for adjacent same-type items).
- `Protocol/Plist.cs`: `Plist.Parse(bytes)` / `Plist.Write(obj)` / `Plist.Dump` for binary plists (own implementation, no dependency). Maps to null/bool/long/double/string/byte[]/DateTime/List<object?>/Dictionary<string,object?>. Writer handles dict/array/int/real/string/data (needed for Phase 4 SETUP bodies).
- `Pairing/Srp.cs`: `SrpClient`, `SrpServer` (test/self-consistency), `SrpParams` (RFC 5054 3072-bit group, g=5, SHA-512, user `Pair-Setup`).
- `Pairing/HapCrypto.cs`: `HapCrypto.Hkdf/Seal/Open/CounterNonce/TextNonce`; `HapEncryptedStream` (2-byte LE length (<=1024) + ciphertext + 16-byte tag, AAD = length bytes, per-direction LE counter nonce).
- `Pairing/HapPairing.cs`: `HapPairing.TransientSetupAsync(conn)` returns `HapSessionKeys(SharedSecret[64], ClientToDeviceKey, DeviceToClientKey)`; `HapPairing.VerifyAsync(conn, PairingCredentials)` implements HAP pair-verify (X25519/Ed25519, `PV-Msg02/03`) for future persistent credentials. **VerifyAsync is untested against hardware** (transient pairing has no long-term keys, so it is not used now).
- `Net/RtspConnection.cs`: RTSP/1.0 client over TCP; `SendAsync(method, uri, body, contentType, headers)`, `EnableEncryption(writeKey, readKey)`; sends CSeq, User-Agent `AirPlay/690.7.1`, DACP-ID, Active-Remote, Client-Instance on each request.
- `AirPlay2Session.ConnectAsync(device, log)`: connect, `GET /info`, transient pair-setup, switch to encrypted channel, prove it with an encrypted `GET /info`. Exposes `Connection`, `Keys`, `Info`, `Device`.
- CLI: `kolonka pair-test [name|any] [-v] [--timeout s]` (verbose dump redacts name/ids/MAC/addresses/keys).
- Tests (tests/Kolonka.Tests/PairingTests.cs): TLV8, framing round trip + tamper + layout, HKDF check against manual HMAC-SHA512, SRP client/server agreement + wrong PIN + group sanity, plist round trip with an anonymised /info-shaped fixture and a hand-built bplist. 64 tests total pass.

## Protocol findings (HomePod mini, OS 27.2)
- Port 7000, RTSP/1.0 (not HTTP/1.1) works for `/info` and `/pair-setup`. `GET /info` works before pairing and returns a 2 KB binary plist.
- pair-setup M1 TLVs: State=1, Method=0, Flags(0x13)=0x10 (transient). M2: State, Salt(16), PublicKey(384). M3: State=3, PublicKey(A,384), Proof(64). M4: State=4, Proof(64). SRP: k=H(N|pad(g)), u=H(pad(A)|pad(B)), x=H(salt|H("Pair-Setup:3939")), K=H(S) (S unpadded), M1=H(H(N)^H(g)|H(user)|salt|A|B|K), M2=H(A|M1|K). Worked without any tweak.
- Header `X-Apple-HKP: 4` is sent on pair requests (transient/system pairing hint); not verified whether it is required.
- **Transient pairing needs no pair-verify**: K (64 bytes) is used directly: `HKDF-SHA512(K, salt "Control-Salt", info "Control-Write-Encryption-Key")` = client->device key; `...Read-Encryption-Key` = device->client. Nonce counters start at 0 for the first encrypted request.
- /info keys of note: `features` (decimal 64-bit), `featuresEx`, `statusFlags`, `model`, `pk`, `pi`, `deviceID`, `macAddress`, `initialVolume`, `volumeControlType`=3, `supportedFormats` {audioStream=21235712 (0x1450000), bufferStream=-577021992844656640, lowLatencyAudioStream=33554432}, `supportedAudioFormatsExtended.bufferStream` (list of format ids 19..75), `keepAliveSendStatsAsBody`, `playbackCapabilities`. There is no `audioFormats`/`audioLatencies` list in this OS version (use supportedFormats bitmasks; Phase 4 must decode them: audioStream 0x1450000 = bits 16, 18, 20, 24 which map to ALAC/AAC-class formats in the community format table - to be confirmed in Phase 4).
- The HomePod did not require FairPlay for the pairing/control step. Whether the SETUP/RECORD of a realtime stream demands FairPlay (`et=3/5`) or accepts transient-pairing keys (shared secret -> stream key via HKDF) is Phase 4's first question; reference implementations that stream to HomePods use the transient shared secret with `Events-Salt/Control-Salt`-style HKDF labels (`Events-Write-Encryption-Key`, `DataStream-Salt`, etc.).

## Open issues / next
- Keep-alive: the control TCP connection must stay open and probably needs periodic requests; not exercised yet.
- IPv4 only (PreferredAddress); IPv6 link-local needs a scope id.
- Persistent pairing storage (DPAPI) is design only: store `PairingCredentials` (client id, Ed25519 private key, device public key) per device id with `ProtectedData.Protect(…, CurrentUser)` under `%APPDATA%\Kolonka\pairings.bin`. Not needed for transient pairing, which the HomePod accepts without PIN.
- `RtspConnection` is single-request-at-a-time, reads byte-wise (fine for control traffic); Phase 4 may need an unsolicited-message reader for the event channel (separate TCP connection with its own HKDF keys).
- Phase 4 starts from `AirPlay2Session`: next is `SETUP` (plist) for timing/event, then `SETUP` for audio, `RECORD`, RTP.
