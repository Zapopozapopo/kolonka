# Phase 2 handoff: Audio capture and encoding

## What exists (`src/Kolonka.Audio`, depends on NAudio.Wasapi 2.2.1, MIT; no reference to Kolonka.Core)
- `AudioFormat`: constants 44100 Hz / 16-bit / 2 ch / 352 samples per frame (1408 PCM bytes, ~7.98 ms).
- `AudioFrame(byte[] Pcm, uint RtpTimestamp, int Peak, bool IsSilent)`: interleaved 16-bit little-endian PCM. `RtpTimestamp` = sample counter of the first sample (+352 per frame, wraps at 2^32, random start per source).
- `PcmInputFormat`, `SampleConverter`: Float32/Int16/Int24/Int32, mono/stereo/5.1/7.1 (centre and surrounds folded to stereo, LFE dropped) to stereo float.
- `StreamingResampler`: stateful stereo resampler, 4-point cubic interpolation, bit-exact passthrough at 44.1 kHz.
- `FrameAssembler`: capture bytes in, `AudioFrame`s out (convert, resample, 352-framing, timestamps, peak/silent flag). `PushSilence(n)` injects zeros; `TotalSampleFrames`, `NextTimestamp`. Not thread-safe.
- `SilenceDetector(hangTime)`: `Observe(frame)`, `IsIdle` (true after hangTime of continuous silent frames), `ConsecutiveSilentFrames`. Silent = peak <= 4 (16-bit units, about -78 dBFS; configurable in `FrameAssembler`).
- `FrameBuffer(capacity=512)`: thread-safe bounded FIFO on `System.Threading.Channels`; drops oldest when full (`DroppedFrames`); `Write`, `TryRead`, `ReadAsync(ct)`, `Clear`, `Complete`.
- `IAudioSource` (`Start(deviceId?)`, `Stop`, `TryRead`, `ReadAsync`, `FramesAvailable`, `StatusChanged`, `State`, `CurrentDevice`, `DroppedFrames`) and `WasapiLoopbackSource`.
- `AudioDevices`: `ListRenderDevices()`, `GetDefaultRenderDevice()`, `Find(idOrNameSubstring)`.
- `Encoding/`: `IAudioEncoder { Codec, MaxEncodedSize, Encode(pcm, output) }`; `AlacVerbatimEncoder` (+ `MagicCookie()`), `PcmBigEndianEncoder`; `AudioCodec` enum has `AacEld` reserved for later.

### WasapiLoopbackSource behaviour
- `Start(null)` follows the system default render device (restarts on default change); `Start(id)` pins a device.
- Device removed/disabled/format change: capture restarts; state `WaitingForDevice` and 1 s retries until the device is back. RTP timeline continues (same assembler).
- WASAPI loopback delivers nothing while idle. A 20 ms supervisor tick fills the timeline with digital silence if no data arrived for 250 ms, keeping samples produced in step with the wall clock (100 ms headroom left for late bursts). Those frames have `IsSilent = true`, so a sender can pause on `SilenceDetector.IsIdle` but still has a continuous timeline when it resumes.

## Codec choice
- RECON shows the HomePod mini advertises `cn=0,1,2,3` (PCM, ALAC, AAC, AAC-ELD) in its RAOP TXT; the AirPlay 2 features word has audio and buffered-audio bits set. So PCM, ALAC and AAC-ELD are all candidates.
- Default for phase 4: **ALAC, 352 samples/frame, 44.1 kHz/16/2** (the classic AirPlay realtime format). `AlacVerbatimEncoder` writes valid *uncompressed* ALAC frames (ID_CPE, isNotCompressed=1, ID_END): 1412 bytes per frame, ~1.4 Mbit/s, trivial on LAN. Bytes start `20 00 02` (checked in a test).
- `PcmBigEndianEncoder` (raw L16, network order) exists in case the receiver is happier with PCM; which payload type/`ct` to request in SETUP is a phase-4 decision to verify against the HomePod (not yet verified on hardware).
- To swap in a real ALAC compressor or AAC-ELD, implement `IAudioEncoder`; nothing else changes. `AlacVerbatimEncoder.MagicCookie()` gives the 24-byte ALAC config for receivers that want it.

## CLI (`src/Kolonka.Cli`)
- `kolonka devices`: list render devices (`*` = default).
- `kolonka capture [--seconds N] [--out file.wav] [--device id|name] [--no-meter]`: captures through the full pipeline, prints a dBFS bar meter, frame/silence/peak stats and average ALAC bytes per frame, writes a 44.1/16/2 WAV. Exit code 3 if only silence was captured.

## Verification
- `dotnet build` clean; `dotnet test`: 44 tests pass (21 discovery + 23 audio): sine through 48 kHz float to 44.1 kHz (frequency within 5 Hz, amplitude within 1%), chunk-size independence, passthrough bit exactness, mono/24/32-bit/5.1 conversion, clipping, frame size and timestamps (incl. wrap), silence flags and detector, ALAC round trip through an independent reference decoder written in the test, header bytes, cookie, PCM byte order, ring buffer (FIFO, drop-oldest, async wait, cancel, concurrent producer/consumer, clear/complete).
- Live on the owner's PC (device: default speakers, mix format 48 kHz / 8 ch / Float32): a 440 Hz tone played through `System.Media.SoundPlayer` while `capture --seconds 3 --out` ran. 365 frames = 2.91 s, 0 dropped, WAV header 44.1k/16/2, RMS ~10950, peak 32280, dominant frequency ~437 Hz. Other audio was also playing on the PC during the test, so the idle-gap silence fill and device hot-swap were **not** exercised live (only reasoned about).

## Open issues
- Idle gap fill and device removal/default-change handling are untested on hardware; try: stop all audio and run `capture`, then unplug/switch default device mid-capture.
- Resampler is cubic interpolation, no anti-alias lowpass; fine for music, aliasing possible on 96/192 kHz content with ultrasonic energy. A polyphase/windowed-sinc resampler can replace it behind `StreamingResampler`'s shape.
- No dither when converting float to 16-bit.
- No volume/gain stage and no exclusion of Kolonka's own output (irrelevant until the app plays something).
- `FramesAvailable` fires on a background thread once per capture packet; consumers should use `ReadAsync` or `TryRead` loops.
- Loopback of a device that is itself an AirPlay virtual device, or exclusive-mode streams, is not handled.
- docs/RECON.md carried an uncommitted edit by the lead session; it is included in the Phase 2 commit.
