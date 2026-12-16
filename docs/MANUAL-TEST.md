# Phase 8: manual test checklist (for the owner)

Use the HomePod mini at a **quiet volume** (10-15 %). Tick a box only when you actually saw/heard the result; write down anything odd with the time, then look at `%APPDATA%\Kolonka\logs\kolonka.log`. Everything below is *unverified on real hardware/OS events* unless stated otherwise (see `docs/CODE-REVIEW.md` for what is verified).

Build the installer first: `powershell -ExecutionPolicy Bypass -File scripts\build-release.ps1` -> `artifacts\Kolonka-Setup-<v>.exe` (also `...-win-x64.zip`, portable).

## A. First run and basic playback
- [ ] Start Kolonka (zip: `Kolonka.exe`; or installed). Tray icon appears; left click opens the popup, right click shows the menu.
- [ ] The HomePod is listed within ~10 s. Switch it on: state goes Connecting -> Connected, no PIN or pairing prompt.
- [ ] Play music on the PC (any player/browser): you hear it on the HomePod (expected delay about 2 s).
- [ ] 10 minutes of music at the default 2 s latency: no dropouts or crackles. If there are, try 3 s / 4 s in Settings and note which one fixes it.
- [ ] Level bar in the popup moves with the music; stops when you pause.
- [ ] Volume slider of the device changes loudness smoothly; master volume too. Both survive a restart of Kolonka.
- [ ] Switch the HomePod off: sound stops, no error. Quit from the tray menu: sound stops, process gone (Task Manager).

## B. Audio source and devices
- [ ] Source picker: "System default output" follows a change of the default output (e.g. speakers -> headphones): audio keeps flowing within a few seconds.
- [ ] Pick a specific output device as source, then unplug/disable it: status says waiting; plug back: capture resumes by itself.
- [ ] Plug/unplug headphones or a USB DAC while streaming with "System default output".
- [ ] Silence mode "Pause sending while silent": pause the music for longer than the timeout, resume: audio returns without needing a reconnect.

## C. Resilience (not verified on real events)
- [ ] **Sleep/resume:** speaker on, sleep the PC 1 min, wake: audio returns by itself within ~30 s, no error toast. Repeat with 10+ min / hibernate. Sleep with the speaker *off*: nothing starts on wake.
- [ ] **Network off/on:** while streaming turn Wi-Fi off/on (or unplug/replug Ethernet, switch band, toggle VPN): audio resumes in < 30 s; log shows "network changed: restarting device discovery". With no network at all the popup says "No network, retrying..." and recovers.
- [ ] **Receiver unplugged:** unplug the HomePod for 30 s while streaming: "Reconnecting" state, one toast after ~10 s; replug: reconnects by itself. Also start Kolonka while it is unplugged (start-up retries about 8 s, then toggle manually).
- [ ] Start with **no audio output device** (disable all outputs): app does not crash; recovers when one is enabled.

## D. Persistence, autostart, installer
- [ ] Settings window: "Launch at login" on -> reboot/sign out and in: Kolonka starts in the tray (minimised), the previously enabled speaker reconnects (auto-connect). Off again: the `HKCU\...\Run` value `Kolonka` is gone.
- [ ] Reboot persistence of volume, latency, source and device on/off state.
- [ ] Installer (as admin): Start-menu entry, uninstall entry, optional autostart task works. **Firewall:** `Get-NetFirewallRule -DisplayName 'Kolonka*' | Get-NetFirewallAddressFilter` shows `RemoteAddress = LocalSubnet` for `Kolonka.exe` and `Kolonka.Cli.exe` (UDP, inbound, program-bound). Audio and the HomePod's timing requests still work with the rule in place and the Windows firewall on (check the log: "timing request from receiver").
- [ ] Uninstall: files, Start-menu entry, Run value and both firewall rules removed; `%APPDATA%\Kolonka` kept. SmartScreen warns about the unsigned installer: expected.
- [ ] Second launch while running: shows the existing popup instead of a second tray icon.

## E. Resources and look
- [ ] After 1 h of streaming music: Task Manager shows Kolonka CPU around 0-1 % and private memory flat (no steady growth); log has no repeating errors; log file(s) are in `%APPDATA%\Kolonka\logs\` and stay small (rotated at 2 MB, 7 kept).
- [ ] Light theme and dark theme (Windows Settings -> Personalization -> Colours), also changing it while the app runs; the tray icon is visible on a light and on a dark taskbar.
- [ ] High-DPI (150 %/200 % scaling) and a second monitor: popup opens next to the tray icon, nothing clipped.
- [ ] Tray overflow: pin the icon; balloon notifications appear for a connection error.

## F. Items from earlier phase handoffs that are still unverified
- [ ] Multi-room sync/drift, joining a running stream, offset changes mid-stream: needs a **second AirPlay 2 receiver** (only the single-HomePod path is verified). Stereo-pair/room grouping (`pgid`/`igl`) is a guess.
- [ ] Windows 10 (only Windows 11 was used).
- [ ] The log viewer, copy-log button and "Test tone (diagnostic)" source in the Settings window.
- [ ] If anything logs `FATAL` or the app disappears: send the last 100 lines of `kolonka.log` (it contains your speaker names and local IPs: review before sharing).

## G. Low delay (see `docs/LATENCY.md`)
- [ ] Settings/popup "Delay": 2 s (default) is selected on a fresh install; 10 min of music at 2 s has no clicks (this is the regression check for the new event-driven capture).
- [ ] Switch to 1 s, then 0.75 s, then 0.5 s with music, 10 min each: note clicks/dropouts per minute. Labels "may glitch on weak Wi-Fi" appear on 0.5/0.75 s and the hint line under the selector changes. Changing the value reconnects with a ~2 s gap and keeps playing.
- [ ] Walk away from the router or start a big download while on 0.5 s: dropouts expected; at 2 s they must not appear. Note the delay at which your Wi-Fi starts to glitch.
- [ ] Real delay by camera/clap (LATENCY.md section 7, step 4): does the HomePod follow the setting (0.5 s -> about 0.6 s behind the PC sound)? Write the numbers down.
- [ ] Video: with a video player that has an audio-delay control, delay the picture to match at 0.5 s and 2 s; note the value that looks in sync.
- [ ] Capture path: play through Bluetooth headphones / USB DAC / a virtual cable as the *Windows output* (the source of the loopback) and check the music is still smooth (event-driven loopback; the log shows "falling back to polling" if the device refuses it).
- [ ] Log line "power throttling opt-out: ok" is present at start; with Windows "Efficiency mode" shown in Task Manager the Kolonka process must not be in it after a few minutes in the tray.
- [ ] Settings -> "Copy sanitized log": paste somewhere, confirm no IP/MAC/speaker name remains.
- [ ] **Video sync (see LATENCY.md section 13):** Test sync clip: flash and beep coincide at trim 0 within ~100 ms; adjust the trim until they do and check it is still set after restarting Kolonka. Play a YouTube link and a local file "in sync": lips match. Check at Delay 0.5, 0.75 and 2 s. Note the player used and the trim needed.
- [ ] Fresh settings: default Delay is 0.75 s; an old settings.json keeps its saved delay.

## H. Stability (see `docs/STABILITY.md`)
Every 5 minutes the log gets one `health:` line (uptime, working set, private bytes, handles, threads, GDI/USER objects, GC counts and pause, CPU seconds, plus the engine: send-gap p99/max, gaps over 20/50 ms, retransmits, reconnects, watchdog restarts). Compare the first and the last line of a long run.
- [ ] **Silence feed:** pause all audio for 30 s while connected: `kolonka capture --seconds 8` with nothing playing must report about 8 s of frames (silent), and the log must show no `watchdog:` lines. (Regression check for the empty-buffer bug that starved the speaker in silence.)
- [ ] **Multi-hour run (3 h+) while using the PC normally:** in the last health line vs the first one: private bytes grew < 30 MB, handles < +60, threads < +5, `gc x/y/z` gen2 count grows slowly, `reconnects` and `watchdog` stay 0, `>50ms` stays 0. `%APPDATA%\Kolonka\logs` stays under ~6 MB in total.
- [ ] **Real sleep/resume:** close the lid / Start -> Sleep for 5 min, wake: the speaker reconnects within ~30 s with no manual action; log shows `system suspending` then `system resumed`.
- [ ] **Wi-Fi roaming / switching network (or unplug and replug Ethernet):** discovery restarts (`network changed: restarting device discovery`), the speaker reconnects, no restart of the app needed.
- [ ] **Settings durability:** Settings window -> change delay; kill Kolonka from Task Manager during a slider drag; start again: settings are the last saved or the previous good ones (`settings.json.bak`). Corrupt `settings.json` by hand (type garbage): start -> balloon "settings file was damaged", log says restored/reset, `settings.json.bad` kept.
- [ ] **Single instance:** start Kolonka.exe twice: the second shows the first one's popup and exits (also with the first started from another folder).
- [ ] **Read-only data folder** (make `%APPDATA%\Kolonka` read-only via a test `--data-dir`): balloon says settings/log folder is read-only; the app still plays.
- [ ] Settings -> **Copy diagnostics**: paste into a text editor: version, OS, counters, settings and log are present; no IP, MAC, speaker name or your user name.
- [ ] **Installer upgrade:** install version N, run it, install version N+1 on top: the running app quits by itself, settings and speaker volumes are kept, the firewall rule exists once. **Uninstall:** firewall rule and the autostart entry are gone; the dialog asks about deleting `%APPDATA%\Kolonka` (default No).
- [ ] **Latency creep after idle:** connected and idle (nothing playing) 30-60 min (overnight is best), then play music/video: sync is as at the start, the first health: line afterwards shows lead under ~40 ms, esyncs 0. Optional stress: suspend the Kolonka process for 5 s while music plays (Process Explorer): sound resumes in sync, log shows `audio pump fell behind`.
- [ ] **Silent failures (docs/STABILITY.md 2d).** Start a video with sound going to the HomePod, then, one at a time, wait 3-5 min and check that sound is still on the HomePod (the popup row should say *Connected*, never anything else if it is):
  1. let the **monitor turn off** (set "Turn off my screen after" to 1 minute in Windows power settings, wait, then move the mouse);
  2. **lock** (Win+L) for 3 min, unlock;
  3. **sleep** (Start -> Sleep), wake with the keyboard;
  4. switch the **default output** in Windows (headset <-> speakers) while a video plays: sound must follow within ~3 s (capture follows the default);
  5. power the headset off and on (or unplug/replug USB): same;
  6. (optional) restart the audio service: `Restart-Service Audiosrv -Force` in an admin PowerShell: sound must come back by itself within ~15 s.
  If sound is missing, the row/tray must NOT say Connected (it says *Capture lost: restoring...* or *Not responding...*) and must recover on its own; if it stays wrong, send `%APPDATA%\Kolonka\logs\kolonka.log` from 2 min before the event (look for `power:`, `session:`, `audio device event:`, `audio: restarting:`, `engine state:`, `wake`, `supervisor did not run`) and the next `health:` line.

## I. Browser A/V sync extension (see `docs/AV-SYNC-EXTENSION.md`)
Needs Chrome or Edge, the HomePod, a phone (slow-motion video) or a clap/flash test video. Not verified by anyone with the real HomePod yet.
- [ ] Kolonka running, **not** streaming: `Invoke-WebRequest http://127.0.0.1:47321/av-sync` fails (nothing listens). Start streaming: it returns `{"streaming":true,"delayMs":N}` with N = delay + 93 + trim (same as the popup's *Picture waits*). Stop: it fails again.
- [ ] Load the extension unpacked (`chrome://extensions`, Developer mode, Load unpacked, `browser-extension\extension`). Write down exactly what Chrome/Edge showed (warnings, the developer-mode bubble at next start) and send it back.
- [ ] Toggle **off** (default): play YouTube while streaming: sound is late by the delay as before; popup says it does nothing.
- [ ] Toggle **on**, *Allow on this site* on youtube.com (note Chrome's prompt text), reload the tab, stream at the 0.75 s default: popup shows "Attached ... shifting by ~843 ms"; play a clap/flash video: picture and sound line up within about 45 ms. Adjust with *Video sync trim* in Kolonka if it is consistently early/late, and note the value.
- [ ] Stop Kolonka's streaming while the page plays: after ~1-2 s the page's own audio is no longer shifted (a short skip is expected).
- [ ] Seek forward in the video: no words clipped after the seek (the page may jump about the delay back, that is the pre-roll). Start a video from the beginning: the first ~0.85 s of sound is not heard (known, unavoidable).
- [ ] Twitch (any stream): popup says attached, sync is right; if the player breaks, turn off *Also hook Media Source players in a Web Worker* in the options and tell me.
- [ ] A site that is not allowed: the popup says it does nothing there. *Remove* a site in the options page: Chrome no longer lists it under Site access.
- [ ] Netflix/DRM sites (owner's account): attach status and sync; report breakage.
- [ ] **Settings -> Browser sync tab:** looks clear in light and dark theme; the dot is amber while no speaker plays and green while streaming; *Open Chrome/Edge extensions*, *Open folder* and *Copy folder path* work; the folder shown exists after a zip/installer install.
