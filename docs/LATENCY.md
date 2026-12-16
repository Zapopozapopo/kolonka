# Low playout delay: measurements and recommendation

Scope: how low can Kolonka's playout delay go on the owner's HomePod mini (AirPlay 2) before it becomes unstable, and what on the Windows side helps. **I cannot hear audio.** Everything below is objective protocol/pipeline data; whether a given delay *sounds* clean must be confirmed by ear (commands at the end). Raw CSVs: `docs/latency-data/`.

## 1. What "latency" is in this code

- `StreamerOptions.LatencySeconds` / the UI "Delay" is the **receiver playout delay**: the control-channel sync packet (once per second) says "the audio with RTP timestamp `rtpNow - latency * 44100` is being played right now" (`SharedTimeline.TrySyncPoint`). We send every packet at its production time, so the receiver holds each packet for `latency` seconds before playing it. The same value is advertised in the stream SETUP (`latencyMax = max(88200, latency + 1 s)`, `latencyMin = 11025` = 0.25 s).
- It is fixed for a session. Changing it in the app rebuilds the group and reconnects (a ~2 s gap).
- The delay you hear after the picture is `latency + capture (10-60 ms, see 4.1) + network (~1-5 ms) + receiver render (the HomePod reports arrivalToRenderLatencyMs = 70 in the stream SETUP reply)`.
- There is **no safety margin knob**: the usable robustness is simply `latency` minus the above. A network stall longer than that is a dropout.

## 2. Method

`kolonka latency-sweep` (new, `src/Kolonka.Cli/LatencySweepCommand.cs`) drives the product's own engine (`ReceiverService`: source -> ALAC -> `StreamGroup` -> `ResilientStreamer`) per latency for N seconds at 10 % volume, after a 2 s warm-up, and prints deltas of:

- receiver side: retransmit requests (count and packets requested, packets we could not resend), timing requests and our reply delay, feedback OK count, event-channel messages, reconnects, frames dropped while down, timeline gaps skipped;
- send pipeline: `iv` = interval between frames handed to the sender (ideal 7.98 ms), `cost` = time inside `StreamGroup.SendFrame`, `pkt` = per-packet build+encrypt+`sendto`; source dropped frames;
- process: CPU % of one core, GC counts and total GC pause, allocation rate, working set, threads.

Setup: Release-equivalent (Debug config with `Optimize=true`, because the Release exe found no devices while the Debug exe did, most likely a Windows firewall rule bound to the Debug exe path; I did not touch firewall rules). PC on wired Ethernet, HomePod mini (OS 27.2) on the home Wi-Fi. Tone source unless noted. Windows 11, 12 logical cores, .NET 8.0.33, workstation concurrent GC.

Debug-only impairment knobs (compiled out of Release, like the other `KOLONKA_*` knobs): `KOLONKA_LOSS=<percent>` drops that share of outgoing packets, `KOLONKA_STALL=<ms>@<period s>` holds all packets for `<ms>` every `<period>` s and then sends them in one burst.

## 3. Results on the HomePod mini

### 3.1 Clean network, tone, 60 s each (`tone-sweep-5s-to-0.25s.csv`)

| delay (s) | packets | retransmit requests | reconnects | iv p50 / p99 / max (ms) | CPU (% of 1 core) | GC gen0/1/2 | GC pause (ms) |
|---|---|---|---|---|---|---|---|
| 5 | 7517 | 0 | 0 | 8.1 / 9.6 / 10.7 | 2.2 | 2/1/0 | 4.0 |
| 2 | 7517 | 0 | 0 | 8.1 / 9.6 / 10.6 | 2.3 | 2/0/0 | 1.5 |
| 1.5 | 7517 | 0 | 0 | 8.1 / 9.6 / 13.6 | 3.0 | 2/0/0 | 1.9 |
| 1 | 7517 | 0 | 0 | 8.1 / 9.5 / 10.6 | 1.9 | 2/0/0 | 1.4 |
| 0.75 | 7518 | 0 | 0 | 8.1 / 9.5 / 10.5 | 2.4 | 2/1/1 | 4.0 |
| 0.5 | 7517 | 0 | 0 | 8.1 / 9.5 / 11.6 | 2.6 | 2/0/0 | 1.5 |
| 0.35 | 7518 | 0 | 0 | 8.1 / 9.6 / 10.7 | 2.9 | 2/0/0 | 2.0 |
| 0.25 | 7517 | 0 | 0 | 8.1 / 9.6 / 12.9 | 2.4 | 2/0/0 | 1.1 |
| 0.15 (30 s) | 3759 | 0 | 0 | 8.1 / 9.5 / 11.0 | 2.2 | 1/0/0 | 2.6 |
| 0.10 (30 s) | 3759 | 0 | 0 | 8.1 / 9.5 / 12.5 | 2.4 | 1/1/0 | 3.2 |

Every request of every run was answered 200, timing requests were answered, feedback stayed OK, working set flat (a few MB), per-packet send cost p99 0.2 ms, allocation ~270 KB/s (the tone generator's buffers; the loopback path allocates ~230 KB/s). **The HomePod accepted every delay down to 0.1 s without error and never complained.** On a loss-free LAN the delay has no effect on any metric the sender can see; the CPU/GC columns vary by noise, not by delay.

### 3.2 Does the receiver recover from loss at low delay? (`tone-1pct-loss.csv`, 40 s each, 1 % of packets dropped on purpose)

| delay (s) | retransmit requests | packets requested | requests we could not serve |
|---|---|---|---|
| 2 | 66 | 66 | 0 |
| 1 | 63 | 63 | 0 |
| 0.5 | 64 | 64 | 0 |
| 0.25 | 64 | 64 | 0 |

The HomePod asks for each missing packet individually (1 packet per request, no batching) at **every** delay, including 0.25 s, and we resend each from the 1024-packet backlog. Retransmit round trip on this LAN is a few ms, far below 0.25 s. Whether the *retransmitted* packet arrived in time to be played cannot be seen from the sender; it should (budget 250 ms minus ~70 ms render), but this is an ear check.

### 3.3 Network stall (`tone-300ms-stall.csv`, 300 ms stall every 10 s, 40 s each)

Zero retransmit requests at all delays: a delayed packet is not a lost packet, so the HomePod does not ask for it. At 2 s, 1 s and 0.5 s the burst arrives before its play time. **At 0.25 s a 300 ms stall exceeds the delay, so the oldest packets of the burst arrive late; the sender sees nothing (no event, no error), the listener would hear a short dropout.** This is the physical limit of a low delay: *delay >= longest Wi-Fi stall + ~100 ms*. A weak or busy 2.4 GHz Wi-Fi (Bluetooth/microwave interference, a phone roaming) commonly produces stalls of 100-500 ms.

### 3.4 What the HomePod reports

Nothing useful. The feedback reply (`POST /feedback`, every 2 s) is an empty `streams` list at every delay, and the event channel (TCP) sent **no message at all** in any run. There is no underrun/late-packet indicator we can read, so buffer health cannot be measured from the sender: only retransmit counts and, by ear, dropouts.

### 3.5 Does the HomePod honour or clamp the requested delay?

Not observable from the sender (no clamp or rejection appears anywhere: SETUP, RECORD, FLUSH, sync packets all succeed at 0.1 s; `arrivalToRenderLatencyMs` is 70 for every delay). It could silently use a larger internal minimum. To settle it, measure acoustically (see section 7: a stopwatch/clap test or recording the HomePod with a phone next to the PC speakers). I did **not** use the PC microphone (privacy; nobody asked for it).

## 4. Windows side

### 4.1 Capture cadence: the one measurable win

NAudio's `WasapiLoopbackCapture` is timer-polled: it sleeps half of its 100 ms buffer between reads, so audio reaches us in **~50 ms bursts**. Measured on the real path (loopback source, HomePod, `loopback-*-capture.csv`):

| capture mode | delay (s) | iv p50 / p99 / max (ms) | frames > 16 ms apart (45 s) | retransmits |
|---|---|---|---|---|
| polled (old) | 0.5 | 0.1 / 51.3 / 57.8 | 887 | 0 |
| polled (old) | 0.25 | 0.1 / 51.3 / 57.7 | 887 | 0 |
| **event-driven (new)** | 0.5 | 9.8 / 11.7 / 13.2 | 0 | 0 |
| **event-driven (new)** | 0.25 | 9.8 / 11.7 / 13.7 | 0 | 0 |

`WasapiLoopbackSource` now uses WASAPI event-driven capture (`EventLoopbackCapture`, 50 ms buffer, a callback every engine period of ~10 ms), falling back to the old polling if the device refuses it. Effect: audio is captured 10 ms instead of up to 50 ms after it is played (about 40 ms less delay on average, which matters for lip-sync), and the packets leave in an even 10 ms rhythm instead of bursts of 6, which is the stream the HomePod's jitter handling likes. CPU cost: none measurable. **Risk to check:** some drivers (Bluetooth, virtual cables) might signal the event irregularly; MANUAL-TEST has a step.

### 4.2 Things that did not measurably help (so they are off by default)

Measured with the loopback source and a fake in-process receiver (`--fake`, Windows side only) and on the HomePod. Switches exist in `latency-sweep` (`--timer`, `--thread`, `--gc`, `--all-tunings`, `--no-mmcss`, `--none`, `--stress N`) and in `PumpTuning`.

| what | result | decision |
|---|---|---|
| `timeBeginPeriod(1)` | Only matters for *timer-paced* sources (the test tone: iv p50 14.7 -> 8.1 ms, p99 16.5 -> 9.4 ms). With event-driven capture the pump is not timer-paced: jitter identical with and without (p99 11.3 ms), CPU a bit higher (fewer idle sleeps), battery-unfriendly | off |
| dedicated pump thread + MMCSS "Pro Audio" on it | no difference in idle jitter; under CPU saturation (12 spinning normal-priority threads on 12 logical cores) p99 28 ms vs 22 ms (not better, noisy) | off (thread-pool pump kept: it is the verified path) |
| MMCSS on the **capture** thread | harmless, standard practice, no measurable change in a lab; kept on (first data callback registers the thread) | on |
| `GCSettings.LatencyMode = SustainedLowLatency` | GC is not an issue: ~2 gen0 + 0-1 gen1 collections per minute, total pause 1-4 ms per minute, 0-1 gen2 | off |
| Server GC / concurrent off / TieredPGO / ReadyToRun | not worth a test: allocation is ~250 KB/s, pauses are already ~1 ms; R2R is already used for the published exes | unchanged |
| UDP socket buffers / Nagle | UDP has no Nagle; the control TCP has `NoDelay`. Packets are 1.4 KB at 125/s (1.4 Mbit/s), `sendto` p99 0.2 ms, never blocked | unchanged |
| WASAPI shared-mode buffer | loopback of the shared mix cannot go below the engine period (~10 ms); exclusive mode is not possible for loopback | n/a |

One Windows 11 specific change that is in: **efficiency mode / timer throttling opt-out.** A hidden tray process can be put in EcoQoS and have timer-resolution requests ignored. The app now calls `SetProcessInformation(ProcessPowerThrottling)` at start (`PlatformTuning.DisablePowerThrottling`, logged as "power throttling opt-out: ok"). I could not provoke EcoQoS in the lab, so this is a precaution, not a measured fix.

### 4.3 Wi-Fi

Not under our control. Wi-Fi power saving on the *PC* does not matter (wired here; if the PC itself is on Wi-Fi, disable "power saving" on the adapter and prefer 5 GHz). The stall tolerance of section 3.3 is the Wi-Fi budget.

## 5. Interaction with video and the existing offset mechanism

- The picture is shown immediately; the sound arrives `delay + ~80 ms` later (section 1). At the 2 s default, video is unwatchable unless the player delays the picture; at 0.5 s sound is ~0.6 s late, still noticeable, at 0.25 s ~0.35 s.
- Existing mechanism: **per-speaker latency offset** (Settings window, ms, clamped to +-500; positive = that speaker plays later). It is applied on top of the base delay in the sync packets (`TrySyncPoint`), so it can fine-tune relative to the delay or between rooms. It cannot make the effective delay less than 50 ms (new clamp), and since the base delay is the dominant term the useful lever for video is the **delay setting itself**, not the offset. Negative offset on all speakers is equivalent to a lower delay (and just as exposed to stalls).
- Remaining sound-vs-picture error can be removed in players that have an audio-sync/delay adjustment by delaying the *picture* (for example VLC's and mpv's audio-delay settings; I did not test them). Browsers/streaming sites normally have no such control, so for them a low delay is the only way.

## 6. Recommendation (first pass; the default and the choices were changed afterwards, see sections 11-12)

| item | value | reasoning |
|---|---|---|
| **default delay** | **2.0 s** (unchanged) | The verified "rock solid" setting: 200 s and 100 s HomePod soaks, 120 s loopback run at 2 s with the new capture path: 0 retransmits, 0 reconnects, flat memory. Tolerates ~1.9 s Wi-Fi stalls. |
| **UI choices** | 0.5, 0.75, 1, 1.5, 2 (default), 3, 4, 5 s | 0.5 s is the lowest offered: clean on this LAN, tolerates stalls up to ~0.4 s, but not verified by ear. |
| **settings.json range** | 0.25 - 5 s | 0.25 and 0.35 were clean on the protocol side but leave only ~150-250 ms of stall tolerance; reachable by editing the file, not offered in the UI until the owner's listening test says it is fine. |
| **labels** | 0.5 and 0.75 s: "may glitch on weak Wi-Fi"; hint line under the selector explains the stall tolerance for values <= 1 s | the accurate failure mode is "a Wi-Fi stall longer than the delay is a dropout" |
| **StreamGroup minimum** | 0.1 s (was 0.75) so the CLI can sweep; effective delay incl. offsets never below 50 ms | |

If the owner hears clean audio at 0.5 s for a good while on their Wi-Fi, a "video" preset of 0.5 s is reasonable; if not, 1 s is the next step. The HomePod did not set a hard floor for us down to 0.1 s, but see 3.5.

## 7. What the owner must verify by ear

Use low volume (10-12 % on the HomePod). Close other heavy network use for the first pass. Wait 15 s between commands (one run started right after the previous process ended got a 403 on pair-setup, presumably the HomePod still held the old session; the next try worked). Build once: `dotnet build -c Release`; the Release exe must be allowed by the Windows firewall (or use the exe that already works for `kolonka list`).

1. **Baseline** (should be perfect): `dotnet run --project src/Kolonka.Cli -c Release -- play --tone --volume 0.1 --seconds 60 --latency 2` and the same with `--loopback` while playing music.
2. For each of **1, 0.75, 0.5, 0.35, 0.25**: `... -- play --tone --volume 0.1 --seconds 90 --latency <s>` then the same with `--loopback` + music. Listen for: **clicks or crackles** (a late/lost packet, a few per minute is the failure signature), **short dropouts or stutter** (stalls), a **pitch wobble or "wow"** (clock trouble, should not happen), a **gap at the start** (the first second is normal).
3. **Weak-Wi-Fi stress** at the lowest delay you liked: walk the HomePod's far room or run a big download on the same Wi-Fi during the run; note when clicks start.
4. **Real delay (honours or clamps?)**: play a video with a visible clap/click (or `kolonka play --loopback` while hitting a key sound in the PC) and film PC speaker + HomePod with a phone; count frames between the PC sound and the HomePod sound (the PC speaker is the reference: remember loopback also hears it). At `--latency 0.5` you expect the HomePod ~0.6 s behind; if it is ~2 s behind at every setting, the HomePod ignores the delay and the low-delay presets are pointless. Please report this number.
5. In the tray app: Settings -> Delay 0.5 s with music for 10 minutes; then 1 s; note clicks. Also confirm the HomePod does not switch to a "buffering" state or restart the track.
6. Measurements again if wanted: `dotnet run --project src/Kolonka.Cli -c Release -- latency-sweep --latencies 2,1,0.5,0.25 --seconds 60` (prints the table of section 3; run `--source loopback --quiet-playback` for the real capture path).

## 8. Not verified / caveats

- No listening was done; no latency was measured acoustically; the HomePod's real minimum is unknown (3.5).
- One receiver, one Wi-Fi, a quiet LAN: retransmit rate on a lossy network may differ. The 1 % loss and 300 ms stall results are injected, not natural.
- Event-driven loopback tested on the default render device only (not Bluetooth, USB DAC, virtual cable, exclusive-mode apps).
- CPU numbers include the in-process quiet tone player and are noisy (1.3-3 % of one core); do not compare rows.
- Measured with an optimised Debug build (see 2); Release should be equal or slightly cheaper.
- The 1 ms timer, MMCSS pump thread and low-latency GC results are from a mostly idle PC and one saturation test; on a heavily loaded PC they may matter. They are one flag away (`PumpTuning`, `latency-sweep --all-tunings`).

---

# Update: end-to-end delay, new defaults and the video launcher

Owner feedback: at 2 s the sound is clearly behind YouTube; TuneBlade ("lowest delay possible") was in sync. Reading its settings (behaviour only, nothing copied) showed it did **not** shift audio system-wide: it launches video in VLC with the picture delayed by its own total latency (a ~0.7 s buffer plus ~0.3 s "system latency" in its model). Kolonka now does the same and also has a much lower default delay.

## 9. Where every millisecond goes (code audit, nothing hidden)

| stage | delay | notes |
|---|---|---|
| WASAPI loopback capture | ~10 ms | event-driven since section 4.1 (was up to 50 ms) |
| resampler | 0 ms when the device is 44.1 kHz, a few samples otherwise | `StreamingResampler` keeps only the filter taps |
| frame assembly (352 samples) | 0-8 ms | one frame batched; `FrameBuffer` has no prefill (frames are forwarded as they complete) |
| ALAC encode / encrypt / `sendto` | ~0.2 ms | p99 measured |
| send pacing | none | frames leave when captured; no pump-side timer |
| network | ~1-5 ms | wired PC to Wi-Fi HomePod |
| receiver playout delay | **the setting** | sync packet says "rtp_now - delay*44100 is playing now" |
| receiver render | 70 ms | `arrivalToRenderLatencyMs` in the SETUP reply, constant at every setting |

`LatencyBudget.SystemLatencyMs = 93` is the sum of the non-setting rows (10 + 8 + 5 + 70). It is an **estimate from the audit and the receiver's report; I could not measure capture-to-ear acoustically.** The owner's clap/camera test below measures the real number and the trim absorbs the difference.

Estimated total sound-behind-picture delay per setting (setting + 93 ms): 0.5 s -> ~0.59 s; 0.75 s -> ~0.84 s (default); 1 s -> ~1.09 s; 1.5 s -> ~1.59 s; 2 s -> ~2.09 s; 3 s -> ~3.09 s.

## 10. What the HomePod honours below 0.25 s

Tested with the CLI on the real HomePod (8 s each, 0.3 s delay): the SETUP `latencyMin`/`latencyMax` values do not change anything observable: `latencyMin=0` and `latencyMin=0,latencyMax=22050` are accepted and the reply is identical (`arrivalToRenderLatencyMs=70`, no retransmits, no errors). Changing the stream `type` from 96 to 103 (buffered) is rejected with `400 Bad Request` (buffered streaming needs a different SETUP flow, not built). Delays of 0.1 and 0.15 s were accepted in section 3.1. Whether the HomePod plays at the requested delay or silently at a larger internal minimum is still unobservable from the sender; the owner's camera test (section 7, step 4, and 13) answers it. Until that is known, 0.5 s is the lowest offered setting and 0.25-0.35 s remains a settings.json-only experiment.

## 11. New defaults and controls

- **Default delay 0.75 s** ("Low delay"), chosen because it is close to the 0.7 s buffer TuneBlade used on this HomePod, clean in all runs here, and still tolerates stalls up to ~0.65 s. Existing installs keep their saved value (a stored 2 s stays 2 s).
- Choices in the popup: 0.5 s lowest (may glitch), **0.75 s default**, 1 s, 1.5 s, **2 s "stable"** (the long-verified safe setting), 3, 4, 5 s. A free-form slider was not added: the list covers the useful range and a change reconnects (~2 s gap).
- Reconnect at low delay: `ResilientStreamer` is delay-independent and unchanged (backoff policy from the code-review follow-up). After a reconnect audio resumes at the same delay; at 0.5 s a Wi-Fi drop longer than the delay is a dropout, then recovery within ~3 s as before. Verified on hardware only at 2 s (`--drop-at`), not re-run at 0.5 s.
- **Fine trim** (popup, "Video sync" section): ms added to the *picture* delay of the video launcher, +/-2000, saved. Positive = the picture waits longer. This is a player-side shift, so negative values work trivially. (Per-speaker offsets in Settings still shift the *sound* by up to +/-500 ms, never below a 50 ms effective delay; they are for multi-room alignment.)

## 12. Video sync launcher

`Play video in sync` (popup) and `kolonka video <url|file> [--player vlc|mpv] [--trim ms] [--latency s] [--dry-run]`:

- computes `picture delay = delay + 93 ms + trim` and starts the player: VLC with `--audio-desync=-<ms>` (VLC: positive delays the audio, so negative plays it earlier, i.e. the picture waits), mpv with `--audio-delay=-<seconds>` (mpv: negative delays the video). The command line is shown in the log and printed by the CLI (`--dry-run` prints without starting).
- Player search: custom path in settings.json (`VideoPlayerPath`), then VLC (registry App Paths, Program Files), then mpv (PATH, WinGet links). VLC is installed on this PC; mpv/yt-dlp are not. The app never installs anything; if none is found the status line says what to install.
- `Test sync`: generates `%TEMP%\kolonka-sync-test.avi` (8 s, white flash and 1 kHz beep starting together every second, made by `SyncTestClip`, no third-party media) and plays it with the current delay. VLC parses it (checked with `vlc -vv`: 2 streams, 200 index entries each) and accepts the option (no error). **Not verified on a screen or by ear:** that the sign and magnitude line the flash and beep up; the sign follows the players' documented semantics.
- Limitation: browser video cannot be delayed; only videos opened through the launcher are shifted. VLC plays YouTube links via its own script, which breaks from time to time; mpv with yt-dlp is more reliable but not installed here.

## 13. Owner sync test (exact steps)

1. Tray popup -> Audio: Delay 0.75 s (default). Turn the HomePod on in Kolonka at 10-12 % volume.
2. Open **Video sync** -> **Test sync**. VLC opens the flash+beep clip. Watch the white flash and listen for the beep: they should coincide. If the beep comes *after* the flash by about X ms, add +X to the trim (the picture waits longer); if before, use -X. Press Test sync again; repeat until they coincide. The trim is saved.
3. Real video: paste a YouTube link or a local file -> **Play video in sync**. Check lips on a talking head; fine-tune the trim in 20-50 ms steps.
4. Compare 0.5 s, 0.75 s and 2 s by changing Delay and repeating step 2: the trim needed should stay near the same value (it only absorbs the ~93 ms estimate error). If it does not, the HomePod is not following the delay: report both numbers.
5. Same from a terminal (prints the exact command): `dotnet run --project src/Kolonka.Cli -c Release -- video --test` or `... -- video "https://www.youtube.com/watch?v=..." --player vlc`. Add `--dry-run` to only print.
6. Camera version without the player: film the PC speaker and the HomePod while the test clip plays and count frames between the two beeps.

## 8. Latency review of the whole chain (manual delay + floor)

Chain, with what each stage costs (measured numbers from sections 3-4, the rest by reading the code):

| stage | cost | verdict |
|---|---|---|
| WASAPI loopback capture (event-driven, shared mode) | ~10 ms engine period | at the floor for shared mode; IAudioClient3 small-period trick could give ~3 ms, not done |
| mix-format -> float -> 44.1 kHz resample (Catmull-Rom) | group delay < 0.1 ms; ~0 CPU when the device is already 44.1k | nothing to gain |
| 352-sample framing | up to 8 ms (one frame), fixed by the protocol (spf 352) | fixed |
| ALAC (verbatim) encode, ChaCha20-Poly1305, `sendto` | p99 0.2 ms per packet, no per-packet allocation | nothing to gain |
| pump (`Channel` -> encode -> `SendFrame`) | microseconds, thread pool | nothing to gain |
| playout delay (sync packet) | the setting: now 5 ms .. 5 s, manual box in the popup | the user's knob |
| HomePod render (`arrivalToRenderLatencyMs`) | 70 ms, fixed by the receiver | the real floor: a delay below ~80-100 ms leaves no margin and crackles |

Found and fixed in this review: after a stretch of silence the loopback source's gap filler kept the produced timeline 100 ms behind the wall clock (`FillHeadroom`) and the real audio that followed inherited that lag for good, so its RTP timestamps were ~100 ms early and the receiver got every packet ~100 ms less ahead of its play time than the configured delay (at a 0.1 s delay: no margin at all, so audible dropouts at the start of sound after any silence, and a drifting picture/sound offset depending on whether silence came first). `WasapiLoopbackSource.OnData` now inserts the missing silence before the first real data after a gap. Not verified by ear or on the HomePod.

Also changed: minimum delay 5 ms (was 100 ms; the stream SETUP also advertised a fixed `latencyMin` of 0.25 s, now capped to the requested delay), "exact delay (ms)" box under the delay list in the popup (applies on Enter / leaving the box; reconnects like the list), hint for delays under 100 ms.
