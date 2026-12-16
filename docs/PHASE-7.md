# Phase 7 handoff: hardening, efficiency, packaging, open-source readiness

**Result: the engine now survives sleep/resume, network changes, discovery failures and capture glitches (unit-tested with fakes; real sleep/resume and network changes could not be exercised here), the per-receiver CPU of the send path dropped about 7x with zero per-packet allocations, `scripts\build-release.ps1` produces a working self-contained single-file `Kolonka.exe` + `Kolonka.Cli.exe`, a portable zip and an Inno Setup installer, and the repo has CI/release workflows, README, CONTRIBUTING, a licence audit and third-party notices. 155 tests pass (22 new), 0 warnings.**

**Live status: the HomePod mini was not visible for the first part of the session (`kolonka list --all` found 0 devices, also after 15 s), then reappeared; a real soak against it was run at the end (see below). Sleep/resume, network changes, device unplug and the installer could not be exercised.**

## 1. Robustness (what was added)
| Area | Behaviour | Where | Verified |
|---|---|---|---|
| Sleep / hibernate | On suspend: remember which speakers were on, switch them off cleanly (TEARDOWN, capture released, mDNS stopped) **without** clearing the saved "on" intent; the OS-thread handler waits up to 4 s for the teardown. On resume: wait 3 s, restart discovery, reconnect those speakers with 8 attempts 4 s apart (the network may take 30 s to come back); one error toast only if all fail; intent stays remembered. | `AppViewModel.Lifecycle.cs` (`SuspendAsync`/`ResumeAsync`), `Kolonka.App/WindowsSystemEvents.cs` (PowerModeChanged) | unit tests with fake events. **Real sleep/resume: not verified** |
| Session lock/unlock/user switch | Logged only. Audio keeps playing while locked, so nothing is torn down. | `ISystemEvents.SessionChanged` | unit test |
| Network change (Wi-Fi roam, cable, VPN, IP change) | `NetworkChange` events are debounced (2.5 s quiet period) into one discovery restart. Rediscovered address/TXT of a connected speaker is pushed into the running link (`UpdateDevice` through `IReceiverService` -> `StreamGroup` -> `ResilientStreamer`) so the next automatic reconnect uses the new IP. Existing sessions are not touched: if the TCP connection survives nothing happens, if not the Phase 4 reconnect supervisor takes over. | `OnNetworkChanged`, `Reconcile`, `StreamGroup.UpdateDevice` | unit tests (burst -> 1 restart, ignored while asleep, address pushed). **Real roam / IP change: not verified** |
| Receiver asleep / unreachable | New: each `/feedback` keep-alive gives up after 6 s (was blocked up to the 15 s read timeout), two in a row mark the link failed so the supervisor reconnects (backoff 0.5 to 15 s forever). UI toast after 10 s of reconnecting (Phase 6). | `AirPlay2Streamer.FeedbackLoop` | by reading/logic only (needs a real stalled TCP peer). Also fixed a latent bug there: cancelling the loop must not set `Failure` |
| Discovery failures (no network, mDNS socket error) | `Start()` no longer leaks a half-created `MulticastService`; the view model catches failures, shows "No network, retrying…" and retries every 10 s until it works; also retried after resume/network change. | `MdnsDeviceDiscovery.Start`, `TryStartDiscovery`/`ScheduleDiscoveryRetry` | unit test (2 failures then recovery). Real "no network" not exercised |
| Audio device hot-plug / default change / removal | Already implemented in Phase 2 (`WasapiLoopbackSource`: follows the default device, `WaitingForDevice` and 1 s retry when the device is removed or disabled, silence fill so the RTP timeline stays continuous). New: the capture pump in `ReceiverService` no longer dies on an exception from the source; it logs, tells the UI ("Audio capture problem: …") and keeps pulling frames. | `ReceiverService.PumpAsync` | pump-survives-failure unit test. **Real device unplug not verified** (would require disabling the owner's audio device) |
| Quick connect/disconnect cycles / leaks | `ReceiverService` takes an optional `ReceiverLinkFactory` so tests and the soak can run the real engine without hardware. | tests + `kolonka soak` | see "Soak" |
| Logging | Rolling log `%APPDATA%\Kolonka\logs\kolonka.log` (2 MB or day change rotates to `kolonka-<timestamp>.log`, 7 kept, flushed per line, never throws). Replaces the old 1 MB `kolonka.log` in the data dir (the in-memory 500-line viewer is unchanged). `AppDomain.UnhandledException` (flushes and closes the file before the process dies), `TaskScheduler.UnobservedTaskException` and the WPF dispatcher handler all log with full exception text. A header line records version, .NET, OS, pid. | `RollingFileLog`, `LogBuffer.Sink`, `App.InstallCrashLogging` | unit tests (rotation by size and day, retention, concurrency, unwritable folder). A real crash was not provoked |
| Installer helper switches | `Kolonka.exe --enable-autostart` / `--remove-autostart` write/remove the HKCU Run value headlessly and exit. | `App.OnStartup` | not run (would alter the owner's registry) |

New view-model knobs (all testable, sensible defaults): `ResumeSettleDelay`, `ResumeConnectAttempts`, `NetworkSettleDelay`, `DiscoveryRetryInterval`, `SuspendTimeout`.

### Soak (leaks) — `kolonka soak [--fake] [--rooms N] [--seconds N] [--cycle N]`
Drives the **real** `ReceiverService` (tone source, encode, `StreamGroup`) through connect -> stream -> disconnect cycles and samples working set, private bytes, managed heap, threads, handles and CPU.
- `--fake` (no hardware): in-process receiver that builds real encrypted RTP packets and fires them over UDP loopback. **1 room, 150 s, 15 cycles of 10 s:** working set 37.3 -> 41.6 MB (plateau after ~60 s), private 15.1 -> 18.5 MB, threads 13 -> 11, handles 272 -> 275, 0 failed cycles, CPU about 2 % of one core. **3 rooms, 75 s, 5 cycles:** WS 37.7 -> 40.6 MB, threads 15 -> 14, handles 280 -> 279, CPU about 2 % of one core (mostly the test-tone generator's `Math.Sin`).
- Unit test `Repeated_connect_disconnect_cycles_release_everything`: 85 cycles, every link and source disposed, threads/heap flat.
- **Live against the HomePod mini (quiet tone, 8 %, `soak any --seconds 200 --cycle 20 --sample 20`): 9 real connect -> stream -> TEARDOWN cycles, 0 failed, ~2 500 packets per 20 s cycle each, 2 retransmit requests in total (served), 0 reconnects, 0 send errors. Working set 57.4 -> 60.9 MB (plateau from 60 s on), private 24.3 -> 26.2 MB, threads 22 -> 18, handles 349 -> 352 (flat), CPU avg 1.6 % of one core (max 2.6 %, mostly the tone generator). The same soak on the pre-Phase-7 build (70 s, 3 cycles): 2.3 % of one core, WS 50 -> 57 MB, handles 340 -> 348. Audibility was not judged by the session.**

## 2. CPU / efficiency (`kolonka bench`, 200 000 iterations, one frame = 8 ms of audio, 125/s)
| Step | Before | After |
|---|---|---|
| ALAC verbatim encode | 25 012 ns/frame (bit-by-bit writer) | **1 460 ns/frame** (byte-shift, bit-identical to the old encoder, kept as `EncodeReference` for the test) |
| RTP packet build + ChaCha20-Poly1305 | 3 799 ns, **1 472 B allocated** per packet | 3 595 ns, **0 B** (builds into the retransmit-backlog slot, no per-packet array; `UdpSocket.SendTo(span, SocketAddress)` with a cached address) |
| Encode + build per receiver | 29 548 ns = 0.369 % of one core | **4 440 ns = 0.054 % of one core** (about 7x less) |
| Garbage per second per receiver | about 184 KB | 0 on the send path (encode once per frame, shared) |
| Capture chain (48 kHz float -> 44.1k/16-bit frames, per 10 ms chunk) | 16.4 µs (0.16 % of a core), 1 844 B | unchanged within noise (already negligible; only a redundant temp copy was removed) |
The ChaCha20-Poly1305 itself (BCL) is now the dominant cost and is already vectorised. The whole-process CPU measured in the soak (about 2 % of one core) is dominated by the synthetic tone and timers, not the send path; real loopback audio costs about 0.2 % more. Backlog memory: 1024 slots x 1.5 KB per receiver, allocated lazily once.
Other measurement worth knowing: **do not use `EnableCompressionInSingleFile` for the tray app**: it keeps every assembly decompressed in private memory (idle private working set 172 MB vs 22 MB uncompressed). The exe is therefore 170 MB on disk, but the installer is 90 MB and the zip 109 MB. The CLI uses compression (not resident).

## 3. Packaging
- `powershell -ExecutionPolicy Bypass -File scripts\build-release.ps1 [-Version x.y.z] [-SkipTests] [-SkipInstaller] [-NoReadyToRun]` -> `artifacts\` (gitignored): `Kolonka-Setup-<v>.exe`, `Kolonka-<v>-win-x64.zip`, `SHA256SUMS.txt`, `stage\` (exes, LICENSE, THIRD-PARTY-NOTICES.txt, README.md, `scripts\allow-firewall.ps1`), `publish\`. Steps: tests, `dotnet publish -r win-x64 --self-contained -p:PublishSingleFile=true -p:PublishReadyToRun=true` for `src/Kolonka.App` and `src/Kolonka.Cli`, smoke test of the published CLI (`--help`), zip, Inno Setup, checksums. Version defaults to `<Version>` in `Directory.Build.props` (new; also sets Authors/Product/Copyright).
- Installer `installer\kolonka.iss` (Inno Setup 6.7, installed with `winget install JRSoftware.InnoSetup`, per-user location `%LOCALAPPDATA%\Programs\Inno Setup 6`; the script also looks in Program Files): admin install to `Program Files\Kolonka`, Start-menu entry + uninstall entry, optional task "Start Kolonka when I sign in" (runs `Kolonka.exe --enable-autostart` as the original user), runs `allow-firewall.ps1` for `Kolonka.exe` and `Kolonka.Cli.exe` (UDP inbound, idempotent), optional "start now", `AppMutex` makes setup/uninstall ask to close a running Kolonka. Uninstall: `--remove-autostart`, removes the firewall rules, leaves `%APPDATA%\Kolonka`.
- `scripts\allow-firewall.ps1` now takes several exes, `-Remove`, checks for admin rights, replaces existing rules.
- App icon: `assets\kolonka.ico` (generated by `scripts\make-icon.ps1`, original artwork), used for the exe and the installer.
- Verified: the build runs end to end (about 2 min), all tests pass inside it, `Kolonka.exe` (170 MB, file version 0.1.0.0) started from `artifacts\stage` with a scratch `--data-dir`, stayed alive for 25 s (26 threads, idle private working set 22 MB), wrote the new log header, and was killed; the published CLI printed its usage. **Not verified:** installing/uninstalling (deliberately not run on the owner's PC), the firewall step inside setup, SmartScreen behaviour, a clean-VM first run. The binaries are unsigned.

## 4. Open-source readiness
- `.github/workflows/ci.yml` (windows-latest: restore, build, test with TRX upload, package, upload artifacts) and `release.yml` (tag `v*`: build with the tag as version, `gh release create` with the installer, zip and checksums; tags with `-` are pre-releases). **Never run on GitHub** (no remote exists); Inno Setup is installed through Chocolatey if the runner lacks it. Expect a first-run fix or two.
- `README.md` (what/how/limits/install/build/troubleshooting/disclaimer, screenshot placeholder), `CONTRIBUTING.md`, `docs/CREDITS.md` (rewritten as a licence audit: all shipped and transitive packages with licence and how it was verified, sources read for understanding, trademarks), `THIRD-PARTY-NOTICES.txt` (MIT, BSD-2 and Apache-2.0 texts).
- Removed `tools/mdns_scan.py` (depended on the LGPL `zeroconf` Python package).
- **Personal-data audit (working tree and full git history, all branches):** grepped for MAC addresses, private/link-local IPv4, IPv6, 32/64-hex strings (keys, ids), UUIDs, `.local` host names, the Windows user name and owner name/e-mail in content, device names, and tracked pcap/capture/key/settings/log files. Findings: only documentation addresses (`192.0.2.x`, `169.254.1.1`, `fe80::1`), placeholder MACs (`AA:BB:CC:DD:EE:FF`, `00:00:00:00:00:00`), a dummy `pk` (`0011…ff`), fake host names (`test-speaker.local`) and Visual Studio solution GUIDs. `docs/PHASE-1.md` states the HomePod's model (AudioAccessory5,1), OS (27.2), features/flags words and "1 IPv4 and 3 IPv6 addresses", which identify a hardware class, not a person or device. Published commits use a GitHub noreply identity. **No device names, real IPs/MACs/device ids/pairing keys or pcaps found.** Re-run before publishing: `git log --all -p | grep -E "([0-9A-Fa-f]{2}:){5}[0-9A-Fa-f]{2}|192\.168\."`.

## 5. Public API / seams added
- `ISystemEvents` (+ `NullSystemEvents`), `AppViewModel(…, ISystemEvents? system = null)`, `AppViewModel.SuspendAsync()/ResumeAsync()`, `IsSuspended`, `IsDiscoveryHealthy`.
- `IReceiverService.UpdateDevice(AirPlayDevice)`, `IReceiverLink.UpdateDevice` (default no-op), `StreamGroup.UpdateDevice`, `ResilientStreamer.UpdateDevice`.
- `ReceiverService(log, sourceFactory, linkFactory)`.
- `RollingFileLog`, `LogBuffer.Sink`.
- `AudioPacketBuilder.Build(…, Span<byte> destination)`, `AlacVerbatimEncoder.EncodeReference`.
- CLI: `soak`, `bench` (the CLI now references `Kolonka.AppCore`).

## 6. Open issues / ideas
- Real sleep/resume, roaming, IP change, audio-device unplug, installer run and a hardware soak are all unverified (see Phase 8 list).
- While suspended the OS may kill the TEARDOWN mid-flight; the HomePod then times the session out by itself (the next connect after resume works with a fresh session: Phase 4 logic).
- `ConnectAsync` for the very first connect of a speaker still tries once (manual) / 3 times (start-up) / 8 times (resume).
- The mDNS cache keeps stale entries across a discovery restart until their TTL expires; a vanished speaker may show for up to 2 minutes.
- No code signing, no auto-update, no Windows 10 testing, no ARM64 build.
- (fixed in the code review) The ReceiverService member dictionary is now a ConcurrentDictionary.
- CLI `play`/`pair-test` do not use the rolling log.

## 7. Phase 8 manual test list for the owner (HomePod mini, quiet volume!)
1. Install `Kolonka-Setup-0.1.0.exe` from `artifacts\` (check the firewall rule appears in Windows Defender Firewall, Start-menu entry, tick/untick autostart), start it, switch the HomePod on, play music: hear it, no dropouts for 10 min. Uninstall: rule and Run entry gone, `%APPDATA%\Kolonka` kept.
2. **Sleep/resume:** speaker on, put the PC to sleep for 1 min (and once for 10+ min / hibernate), wake it: audio returns on its own within ~30 s, no error toast, one "system suspending/resumed" pair in the log. Also: sleep with the speaker switched off, wake: nothing starts by itself.
3. **Network change:** with streaming, toggle Wi-Fi off/on (or unplug/replug Ethernet, switch Wi-Fi band, connect/disconnect the VPN): audio resumes in <30 s; the log shows "network changed: restarting device discovery". Optionally change the HomePod's DHCP lease (reboot the router).
4. **Receiver unreachable:** unplug the HomePod for 30 s while streaming: "reconnecting" state, one toast after ~10 s; replug: it reconnects by itself. Repeat with the HomePod unplugged *before* starting Kolonka (start-up auto-connect retries ~8 s, then a manual toggle is needed).
5. **Audio device:** with the default output set to the speakers, plug/unplug headphones or USB DAC, switch the default output, disable the device in Sound settings: the capture follows or waits ("Audio capture…" message) and recovers; choose a specific source device and unplug it.
6. **Soak:** already done for 200 s with a tone (above); do 1 h of real music: check Task Manager (Kolonka private memory flat, CPU low), the log for errors.
7. **CPU:** Task Manager while streaming: Kolonka should sit around 0-1 % CPU.
8. **Crash log:** nothing to do normally; if the app ever disappears, look at `%APPDATA%\Kolonka\logs\kolonka.log` for `FATAL`.
9. Multi-room drift (needs a second AirPlay 2 receiver), Windows 10 and light theme / high-DPI look: as in earlier handoffs.
10. SmartScreen warning on the unsigned installer is expected.
