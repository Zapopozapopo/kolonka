# Stability and production-readiness pass

Scope: logging bounds, leaks, robustness, build/release quality. Measured first, fixed second, re-measured third.
Everything below was measured on the owner's PC (Windows 11, .NET 8, release build, HomePod mini). Live HomePod checks were limited to
what the owner was already doing: no test tones were streamed to the HomePod; long runs used `kolonka soak --fake` and in-process fakes.

## 1. Baseline (before any change)

Owner's release build, running ~10 h with a HomePod connected (`Kolonka.exe`, sampled every 45 s for 15 min, read-only):

| metric | value |
|---|---|
| working set / private | 189 MB / 107 MB, flat over 15 min |
| handles / threads | 880-924 / 20-23 (sawtooth, no trend in 15 min) |
| GDI / USER objects | 39 / 41-43 (flat) |
| idle-ish CPU while streaming | 0.15-0.26 % of the machine |
| log | 177 KB at 14:46 -> 266 KB at 15:01: **~6 KB/min, ~8.6 MB/day**. 60 % of the lines were protocol echo: `> POST /feedback` + `< RTSP/1.0 200 OK` every 2 s, `capture level` every 5 s, `SET_PARAMETER` per volume tick |
| log policy | 2 MB per file, 7 files + live = 16 MB worst case, rotated by size or day; synchronous write+flush **under a lock in the caller's thread** (audio/send threads could stall on a slow disk); no rate limit, no dedup |
| other disk writers | `%TEMP%\kolonka-sync-test.avi` 9 MB rewritten on every "Test sync" click (and failed if a player still had it open); `kolonka-prof-*` folders in `%TEMP%` are **not** from the product (profiling leftovers of an earlier session; safe to delete) |
| fresh idle process | 114 MB working set, 50 MB private, 630 handles, 26 threads: so 60-80 MB of the 190 MB is what streaming + a few hours add on top of the WPF/WinForms baseline |

Engine alone (`kolonka soak --fake`, 25 min, 147 connect/stream/disconnect cycles, fake receiver, release CLI): WS 41.4 -> 45.3 MB,
private 17.3 -> 17.5 MB, managed heap flat (0.5-9 MB sawtooth), threads 14 -> 11, **handles 301 -> 336 with a drop back to 303 at minute 11**: a
sawtooth, i.e. kernel handles released by finalizers, not leaked. With a forced GC before every sample (`--assert`) they stay flat.

Memory knobs tried on the fresh idle WPF app and on the engine (`DOTNET_gcConcurrent=0`, `GCgen0MaxBudget`, `TieredPGO=0`, `TieredCompilation=0`,
`GCConserveMemory`, invariant globalization): all within +-3 MB of the default (114 +- 3 MB WS), invariant globalization is not usable
(WPF throws "Cannot find non-neutral culture"). **Conclusion: the 190 MB is the self-contained WPF + WinForms + 170 MB single-file runtime image
(mapped pages count in the working set); no cheap runtime switch changes it.** Trimming the working set periodically (`EmptyWorkingSet`) would
make Task Manager look better but causes soft page faults in the audio threads, so it was deliberately not done. Real levers if it ever matters:
drop WinForms (NotifyIcon/Screen) for a tiny Win32 shim, or ship framework-dependent.

## 2. Findings and fixes

| # | Finding (evidence) | Fix | Test |
|---|---|---|---|
| 1 | **Capture fed no frames while the PC was silent.** The event-driven loopback fires with *empty* buffers in silence; `OnData` counted them as data, so `FillGap` never ran: `kolonka capture --seconds 8` with nothing playing returned 0 frames (reproduced with a debug harness: `_lastData` kept advancing, `TotalSampleFrames` stayed 0). The HomePod got nothing between tracks/pauses and had to resync when sound came back: a plausible cause of "sound rips every few minutes". | `OnData` ignores empty buffers. Live check: 735 frames in 6 s of silence (125/s). | manual (needs hardware): MANUAL-TEST H; `kolonka capture` in silence |
| 2 | Logging blocked the caller (sync file write + flush under a lock), unbounded rate, 8.6 MB/day of protocol echo, no total cap, a leftover `File.AppendAllText` path | `RollingFileLog` rewritten: own writer thread, lock-free queue (20 000 lines max, then drop + count), collapse of consecutive near-identical lines ("previous message repeated N more times"), token bucket 100 lines/s sustained (300 burst), 4000 chars per line, rotation 1 MB, 5 files, 14 days, 6 MB total cap enforced on every rotation and at start-up, crash-safe tail on Dispose. Verbose protocol trace (`> `, `< `, feedback, timing, capture level, SETUP...) stays in a 200-line ring (diagnostics bundle) and only the last 25 lines are written as context when an error-looking line appears (at most every 10 s) or `KOLONKA_VERBOSE_LOG=1`. Worst case disk use: live 1 MB + 5 x 1 MB, hard cap 6 MB. | `LogPolicyTests`: dedup, rate limit + overload report, 3 000 000-line storm stays under the cap, 200 000 writes with a full queue never block, age retention, verbose split and error context |
| 3 | In-app log: `LogBuffer` 500 lines (bounded) but `LogText` string rebuild per coalesced line | with ~125x fewer lines the rebuild is rare; coalescing kept | existing + `LogPolicyTests` |
| 4 | Settings write was `File.WriteAllText` + `Move`: a power cut could leave an empty file, no backup, no size limit | temp file + `Flush(true)` + `File.Replace` (previous file kept as `.bak`), load tries `.bak` when the main file is corrupt/oversized (>1 MB), `.bad` copy kept, balloon + log line tell the user; remembered speakers capped at 64 (enabled ones first) | `SettingsDurabilityTests` (5) |
| 5 | No way to diagnose a multi-hour problem after the fact | `HealthMonitor`: one `health:` line every 5 min (first after 1 min) with process counters and engine summary (send-gap p99/max, gaps >20 / >50 ms in that window, retransmits and misses, reconnects, dropped-while-down, capture drops, watchdog restarts); 24 h history ring | `SelfCheckAndCrashTests`, `ChaosSoakTests` |
| 6 | Capture/pump hang would silently starve receivers; `StopSourceAsync` awaited a stuck pump forever while holding the service lock | watchdog: source says Running but no frame for 10 s -> restart capture (at most once per 30 s); pump stop bounded to 3 s | `WatchdogTests` |
| 7 | `ShutdownAsync` waited without limit for a hanging connect | bounded to 5 s, then teardown anyway | existing shutdown tests |
| 8 | Fatal exceptions left only a log line | `crash-yyyyMMdd-HHmmss.txt` next to the log (OS, counters, health history, stack), 5 kept, local only | `SelfCheckAndCrashTests` |
| 9 | Silent failure when `%APPDATA%\Kolonka` is read-only or the disk is full | start-up self-check (write probes, free space < 50 MB) -> log + balloon | `SelfCheckAndCrashTests` |
| 10 | No sanitized support bundle | Settings -> "Copy diagnostics": version, OS, counters, health history, settings, log tail, protocol ring; IP/MAC/speaker names/user name/profile path redacted | `Diagnostics_bundle_has_no_addresses_names_or_user_paths` |
| 11 | Two instances with different data dirs were possible | single instance is system-wide; `--data-dir` + `--allow-multiple` is the test-only escape hatch; `--quit` asks the running instance to exit (used by the installer) | manual |
| 12 | Sync test clip rewritten (9 MB) per click | reused when present | - |
| 13 | Warnings could creep in | `src\Directory.Build.props`: `TreatWarningsAsErrors`, analyzers, deterministic, CI flag; tests keep lax settings | build |
| 14 | Installer: no clean upgrade, uninstall always kept data | `PrepareToInstall` runs `Kolonka.exe --quit` on the old install; uninstall asks (default No) before deleting `%APPDATA%\Kolonka`; firewall rule is rewritten idempotently on install and removed on uninstall (already so); autostart removed (already so). Installer compiles; **never run** | manual |
| 15 | `build-release.ps1` always wrote `artifacts\` | `-OutputDir`, version from an exact git tag if present | script run (zip + installer built) |

Audited and found fine (no change needed): `MdnsDeviceDiscovery` caps entries (128) / hosts (256) / addresses and expires entries every 10 s;
`AppViewModel` subscriptions live for the app's lifetime (singletons) and `Devices` shrinks when a remembered-off speaker disappears;
`TrayController.RefreshIcon` disposes the old icon and destroys the GDI handle (GDI count flat at 37-39); the popup is created once and
only hidden; `IconFactory.CreateWindowIcon` bitmaps are frozen; `ReceiverService` disposes its CTS/pump/source per cycle (existing
`Repeated_connect_disconnect_cycles_release_everything` test) and the new watchdog timer is disposed with the source; RTSP/UDP sockets are
disposed by the streamer (soak handle series is a finalizer sawtooth, flat with forced GC). VLC/mpv are started with `Process.Start(...)?.Dispose()`
(no handle kept); nothing else writes to `%TEMP%`.

## 2b. Second hunt for "silently eats audio" bugs (after the silence-capture bug)

Method: capture-only probes on the real device (no streaming), plus a read of the timeline, pump and reconnect code.
- Capture rate while music plays for 90 s: 11 259 frames vs 11 275 expected (-1.6 permil = 128 ms, i.e. the intended 100 ms silence-fill headroom plus start-up), constant, **not a drift** (the 5-minute health windows of the test app show 125.283 frames/s, nominal 125.284). Longest gap between captured frames: 261 ms = the 250 ms "silence detected" threshold before the filler starts; harmless while the PC is silent, and the first sound afterwards is caught up by the existing `OnData` logic.
- `Timeline.Resync` only corrects a producer that fell *behind* the wall clock. A device clock that runs slow would eventually skip a gap (audible hole), one that runs fast would make the effective delay creep up. Neither shows in the data above, but nothing would have shown it either: the health line now reports `timeline lag` (ms behind(+)/ahead(-) of the wall clock) and `skipped gaps`. **Check these two numbers in the multi-hour run**: lag should stay within a few tens of ms and skipped gaps should stay ~0 while music plays.
- Reconnect backoff had no jitter: now +-20 % so several speakers that dropped together do not retry in lockstep.
- Not changed (by design, measured earlier in LATENCY.md): the send pump runs on the thread pool at normal priority; under heavy CPU load (games, encodes) with a very small delay (<0.3 s) its 8 ms cadence can slip and cause dropouts. If dropouts correlate with a busy PC rather than Wi-Fi, try `PumpTuning.DedicatedThread` + MMCSS (LATENCY.md) before blaming the network; the health line's `send gap >20ms/>50ms` counters show it directly.
## 2c. "Sound is late after a long idle, only reconnecting fixes it" (latency creep)

**Root cause (found by reading the timeline against the stall scenario, reproduced deterministically with a fake NTP clock):** `SharedTimeline`
assigns each frame's RTP timestamp at *send* time and only corrects a producer that fell **behind** the wall clock (`Timeline.Resync`, >250 ms).
A producer that ends up **ahead** keeps that lead forever, and the receiver holds the audio exactly that much longer (the sync packets say
`rtp_now - latency`, our frames carry timestamps `lead` further in the future). Two ways to get ahead, both without any audible symptom at the time:
1. **Stalled sender + captured backlog.** The pump stalls (system hiccup, CPU spike, GC, sleep-ish states) for S seconds while the capture keeps queueing
   frames (up to 512 frames = 4 s). The pump resumes, the timeline jumps forward to the wall clock (behind > 250 ms), then the whole backlog is sent in a
   burst, each frame with the next consecutive timestamp: the stream is now S seconds *ahead*. Test: 3 s stall -> lead 2.5-3.1 s.
2. **Clock-rate difference** between whatever clocks the frames follow (the silence filler uses the QPC stopwatch, music follows the sound device's clock) and
   the system time the sync packets use (`DateTime.UtcNow`, which time sync also *steps*): 100 ppm = 2.9 s in 8 h; a 2 s backwards time step = +2 s at once.
Since the capture fix (silence is now fed continuously), long idle periods are exactly where clock differences accumulate unnoticed, and nothing ever pulled
the stream back. Disconnecting/reconnecting the speaker in the app rebuilds the group and its timeline, which is why that "fixes" it.
(Uint32 RTP wraparound and the uint64/double NTP maths were checked: no problem, covered by a test that wraps the counter.)

**Fix (no protocol change):**
- `SharedTimeline` is now two-sided. When the stream is more than 40 ms ahead of the clock, **silent frames are dropped without advancing the timestamp**
  (hysteresis, stops under 12 ms): wall time catches up one frame period per dropped frame, nothing audible is lost, the receiver sees a continuous
  timestamp sequence. Sound frames are never dropped. Dropped frames are counted (`ahead-skipped`).
- **Backlog guard in the pump:** if more than 25 captured frames (200 ms) are queued, the stale backlog is dropped (newest 4 kept) instead of being sent late
  as a burst; logged as `audio pump fell behind: dropped N stale captured frames`.
- **Last resort self-heal:** if the stream stays more than 500 ms ahead for 60 s (sound only, no silence to recover in), the service rebuilds the group
  (what toggling the speaker off/on does: ~2 s gap) and logs `latency drift: ... re-connecting the receivers to resynchronise`.
- **Diagnosability:** every health line now has `lead X ms (max Y)` = extra delay on top of the configured one (measured per 5-min window), `ahead-skipped`,
  `skipped gaps`, `capture queue`, `backlog-dropped`, `resyncs`. A warning `latency drift: the stream is N ms ahead of the clock ...` is logged (at most once a
  minute) when the lead exceeds 100 ms.

**What to watch in the field** (`%APPDATA%\Kolonka\logs\kolonka.log`, `health:` lines every 5 min): `lead` should stay under ~40 ms (max within a window under ~60 ms);
`ahead-skipped` grows slowly during long idle (that is the self-correction working: 125 per second of lead removed); `resyncs` and `backlog-dropped` should stay 0.
A `latency drift` or `pump fell behind` line points at the moment and size of the cause (the line before it usually shows what stalled).

**Owner verification:** leave the app connected and idle (nothing playing) for 30-60 min (longer is better; overnight is best), then start music/a video and
compare the sync to before. In the log: `lead` in the first health line after playback starts should be ~0-40 ms. To force the old failure on purpose, freeze the Kolonka process for ~5 s (Process Explorer -> right-click -> Suspend, then Resume) while music plays: the previous build stays ~5 s late until reconnect, this one logs `audio pump fell behind` and keeps its delay (the dropped audio is a one-off skip).
app process for 5 s in Task Manager (Analyze wait chain is not needed; use "Suspend" from Process Explorer or `Debug` -> not required): the old build stays 5 s late, this one logs `pump fell behind` and stays in sync.
## 2d. "Monitor off / PC napped: sound stops, video plays on, UI says Connected" (silent failures)

The owner's log (build fad94b2, run from 18:25) has **no** line about suspend, resume, lock, device change or errors around the failure, and
`power throttling opt-out: ok` is logged (that call is process-wide, so it covers every thread; no working-set trimming exists). So the failure is silent:
nothing between the PC's sound output and the HomePod raised an error, and the status was derived from the AirPlay control connection only.
I could not reproduce it on this PC without changing the owner's default device or sleeping the machine, so I audited the code for every way a stage
can stop making progress *without an error* and made each of them detected, reported and repaired. Which of them hit the owner is not known yet
(the new log lines will say; see "What to send").

| # | Hole found in the code | Why it is silent | Fix |
|---|---|---|---|
| 1 | **The silence filler hides a dead capture.** `FillGap` fabricates valid silent frames from a stopwatch whenever the device is quiet. A capture that is wedged (endpoint reset, headset asleep/re-enumerated, driver stall) looks exactly like "nothing is playing": frames keep flowing, the pump watchdog (which only checks "no frames for 10 s") never fires, the link stays connected. | by design of the filler | liveness is judged on the **device's own callbacks** (even empty buffers are a heartbeat), never on our frames: no callback for 3 s after it called back before = stall -> capture rebuilt (re-resolving the default endpoint). Service level: callback age > 8 s while "Running" is also `Capture lost`. |
| 2 | **Default-device following relied on notifications only**, and only for role Multimedia while `_currentId != null`. Notifications are not delivered while the session is suspended/napping, and COM callbacks can be lost after an audio-service restart. A loopback stays bound to the old endpoint (captures silence) while the video app plays to the new default. | no error: the old endpoint is still valid | the supervisor **polls** the endpoint every 2 s (default changed, endpoint missing, endpoint inactive) in addition to notifications (default Console and Multimedia roles); a device that disappears and returns with the same id is picked up; after 10 s without a working device the enumerator itself is re-created (`ICaptureBackend.Reset`). |
| 3 | Event-driven capture on an invalidated endpoint just keeps waiting (NAudio's loop re-waits on a 3 s timeout; no exception, no `RecordingStopped`). | no error | same as 1 (callback heartbeat). |
| 4 | Closing a wedged capture (`StopRecording` joins the capture thread) could block the supervisor forever. | hang | teardown runs on a worker with a 3 s bound; an abandoned session can no longer feed the source (an abandoned session that still calls back would otherwise poison the liveness counters; found by a test). |
| 5 | No display-state / modern-standby awareness: `PowerModeChanged` fires only for S3/hibernate. A monitor turning off, a Modern-Standby nap, an RDP/fast-user-switch audio redirection raise nothing. | no event reached the app | hidden window registered for `GUID_CONSOLE_DISPLAY_STATE`, `GUID_SYSTEM_AWAYMODE` and suspend/resume notifications; every event is **logged** (`power: display off`, `session: SessionUnlock`...) and display-on / user-resume / unlock / console- or remote-connect trigger a *wake*: rebuild the capture, then check the receivers. |
| 6 | **A PC that slept without telling us** (no notification at all) leaves sockets and device stale. | nothing ran, so nothing logged | the supervisor measures its own gaps: a pass more than 20 s late = process frozen/PC slept -> wake handling (capture rebuilt now; receivers judged after 3 s so the network can come back). Works for any cause, notification or not. |
| 7 | **"Connected" meant "TCP control connection open".** A receiver that forgot the session (standby, reset) or a Wi-Fi path that drops UDP while TCP survives stayed "Connected". | the half-open socket only fails after the feedback timeouts, and the UI never showed it | feedback-reply age and timing-request age are tracked per session (`ReceiverStats`); a connected receiver that has not answered a feedback poll (every 2 s) for 10 s is `Receiver not responding`; after 20 s the engine reconnects that receiver (others keep playing), with backoff. |
| 8 | UI states | only Connected / Reconnecting / Error | `Connected` now means link up **and** audio captured. New row/tray states: `Capture lost: restoring...`, `Not responding: reconnecting...`, `Paused: no sound` (pause-when-silent), tray tooltip and icon follow; every transition is logged (`engine state: Streaming -> CaptureLost (...)`). |
| 9 | Stale-backlog drop left the stream behind for good (**found in the owner's log**: after each `audio pump fell behind: dropped 23 frames` the health line shows `lead -210 ms` for the next 20+ minutes) | the dropped frames' time had passed but the RTP timeline had not; nothing below the 250 ms resync threshold corrects a stream that is *behind* | `SharedTimeline.Advance(n)` after a drop keeps the following frames on their real capture time (test: -210 ms without, ~0 with). |

**The `pump fell behind` every few minutes (23-26 frames = 184-208 ms):** the pump does not read for ~200 ms and the capture's queue grows meanwhile. It is
either the capture thread (device/driver delivering late: callbacks 200 ms apart) or the pump thread being starved. This build separates the two: the
capture counts callback gaps over 120 ms (`late callbacks`, log line `capture callbacks were N ms apart`), the warning now says how long ago the last
device callback was, the thread-pool backlog and the gen-2 GC count, and the health line has `callback gap max`. Not yet explained; with a 75 ms delay
every such stall is an audible glitch regardless of the fix in row 9.

**New health-line fields:** `state`, `callback age`, `callback gap max`, `late callbacks`, `device restarts (last: reason)`, `source rebuilds`,
`wake rebuilds`, `supervisor gaps`, `feedback age`, `timing age`, `timing gap max`, `rebuilds` (receivers), `last system event "display off" N min ago`.

**Not hardware-verified:** all of it. The tests use a fake capture backend (`ICaptureBackend`/`ICaptureSession`), fake clock, fake capture source and fake
receiver links: capture goes silent-dead, default switch with and without notification, device invalidated, device removed and re-added with the same
id, hung driver close, audio-service restart, source reported WaitingForDevice, device "Running" but mute, receiver silent with TCP open, resume after 3 h with
no notification, burst of wake hints, UI states. The Windows power window (`WindowsSystemEvents`) and the real NAudio backend are thin and untested
beyond the build; whether the HomePod keeps asking for timing every few seconds is **not** relied on (only recorded: `timing gap max`).

**What to send if it still fails:** the `kolonka.log` lines from 2 minutes before the display turned off until the sound was back (or Settings ->
Copy diagnostics right after). The interesting ones: `power:` / `session:`, `audio device event:`, `audio: restarting: ...`, `capture problem`,
`engine state:`, `wake`, `supervisor did not run`, and the next `health:` line (`state`, `callback age`, `feedback age`).

## 2e. "Sound gone until the video is stopped and played again" (follow-up clues from the owner's log)

Owner's clue: the sound is not lost for good; it returns when the player starts a NEW audio stream, Kolonka is never reconnected. Their log (fad94b2) shows
`pump fell behind: dropped 23-26 frames (184-208 ms)` every 10 min, then every 15-80 s after display/session transitions (Kernel-Power 566, Audio 179).

| Suspect | Verdict |
|---|---|
| Silence gate / "ahead-skipped" dropping real sound | Cannot: `TryNextFrame` only drops frames flagged silent (peak <= 4/32768), never sound; a test jumps the wall clock 6 h forward (frozen process) and asserts the first real or silent frame is sent at once and the timeline is re-anchored (the existing >250 ms resync); the gate (pause-when-silent) re-opens on the first non-silent frame, and now logs `silence gate closed/opened`. |
| **Backlog guard dropped REAL sound** (my previous fix) | **Yes, and it is what made every 200 ms stall audible.** Now: silent frames are dropped from a backlog (timeline advanced), sound only when older than delay + 0.5 s (`SoundBacklogSlackMs`); a normal 250 ms stall's queue is sent as a burst, which brings the stream exactly back on the clock (test: lead after the burst within +-15 ms, 0 frames dropped). Dropped sound is counted and logged (`SOUND`). `SnapIfBehind` (60 ms) re-anchors if the stream is still behind once the queue is empty. |
| **Deaf capture client** (loopback keeps calling back but delivers zeros after a device/session reset; the source app keeps rendering; a new stream makes the audio engine re-init) | Plausible and exactly matches "back after stop/play". New check: every 2 s the **endpoint's own meter** (`IAudioMeterInformation`) is compared with what we captured; meter > 0.01 while we captured nothing for 6 s -> `capture is deaf` -> capture rebuilt (at most once per 30 s, so an exclusive-mode app whose meter lies cannot cause a loop). |
| Packets leave but the receiver discards them / UDP path dead | Suspicion check: sound frames keep entering the pipeline (>= 100) but the receivers' sent-packet counters do not move for 6 s -> receivers reconnected (`no packets leaving`). Not detectable from our side: a receiver that gets packets and discards them (then only the deaf-capture and feedback checks help). |
| Timers around 10 s | Found none that gate sound: pump watchdog 10 s (frames), receiver silence 10 s, stall 3 s, only restart things. |

Pump hardening (the 200-280 ms stalls): the pump now runs on a **dedicated thread** by default with MMCSS "Pro Audio", priority Highest, 1 ms timer resolution,
and per-thread EcoQoS opt-out (`THREAD_POWER_THROTTLING_STATE`) on pump and capture threads, on top of the process-wide opt-out. Not done on purpose: a
`PowerSetRequest` (it would keep the PC from sleeping). What stalls every ~10 min is **still unexplained**; the log now separates capture-thread gaps
(`late callbacks`, `callback gap max`) from pump stalls (`fell behind` line carries last-callback age, thread-pool backlog, gen-2 GCs).

New log/health fields: `silence gate closed/opened`, `captured peak vs endpoint meter`, `deaf restarts`, `backlog dropped: sound/silent`, `re-anchors`,
`gate-skipped`, `send-stall rebuilds`. Not added: "last sync age". Hardware verification still missing.

## 3. After

| metric | before | after |
|---|---|---|
| engine soak (fake receiver, 176 cycles, 30 min, forced GC per sample, `soak --fake --assert`) | WS 41.4 -> 45.3 MB, handles 301 -> 336 (unforced sawtooth) | private +2.2 MB, managed -0.3 MB, handles 301 -> 300, threads 16 -> 11: **ASSERT PASS** (thresholds: private +12 MB, heap +6 MB, handles +25, threads +6) |
| chaos test (275 sleep/resume/network/IP/device/toggle rounds, real view model + service) | - | no thread/handle/heap growth (thresholds 8 / 40 / 6 MB) |
| log growth while streaming | ~6 KB/min (8.6 MB/day) | ~1 KB/min incl. 5-min health lines (the 40 KB/h seen in the first test-app run included error-context dumps triggered by the word "send-errors"; fixed) |
| worst-case log disk use | 16 MB | 6 MB hard cap |
| test-app (instrumented release, streaming, 45 min, owner's profile) | - | WS 170-176 MB, private 91-95 MB, handles 848-929 (sawtooth), threads 23-26, GDI 37, USER 40-42, CPU 0.04-0.25 %: flat, no trend |
| tests / warnings | 189 / 0 | 205 / 0 (warnings are errors in src) |

Idle/streaming memory of the tray app itself is unchanged (see section 1, runtime image cost).

Run `kolonka soak --fake --assert --seconds 1800 --cycle 10 --sample 20` to repeat the engine soak (exit code 4 on growth).

## 4. Remaining risks / needs the owner or real hardware

- Real sleep/resume, Wi-Fi roaming, VPN adapters, IPv6-only: unit-tested with fakes only (MANUAL-TEST H gives the steps).
- A multi-hour live run with the fixed capture (compare the first and last `health:` lines, see MANUAL-TEST H).
- Delay below ~0.3 s on Wi-Fi: any stall longer than the delay is an audible dropout by design (the owner's test at 75 ms matched this; the send path itself showed max 17-19 ms gaps, 0 retransmits in the same window).
- The installer was built and its script compiled but never executed (needs an elevated install on a spare machine/VM).
- 170 MB self-contained exe and ~110 MB idle private memory are the WPF/WinForms cost (section 1).
- Not done: popup GPU surface release, a hard heap limit (would risk OOM in the audio path for no measured benefit).
