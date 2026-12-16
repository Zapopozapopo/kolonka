# Kolonka A/V sync browser extension

Built on `claude/av-sync-extension-0d6dac` from the prototype in `docs/SYNC-OPTIONS.md` section 3 (Option B). Tags: **[measured]** = run here on real Chrome 156 (Windows 11), **[not verified]** = not tried on the real thing.

## What it does
While Kolonka streams, sound reaches the HomePod `playout delay + ~93 ms` after the picture. The extension moves the page's **audio** SourceBuffers earlier by exactly that amount (Media Source Extensions `timestampOffset` / `appendWindow`), so the browser plays each sound that much before its picture and the AirPlay path brings it back in line. Video, decoding, DRM and page content are never touched or read. Works only where the page uses MSE with a **separate audio buffer** (YouTube, Twitch, most DASH/HLS.js players). Plain `<video src=file.mp4>`, native HLS and sites that mux audio+video into one buffer are unaffected (the popup says so).

## Kolonka side: `/av-sync`
`src/Kolonka.AppCore/Services/AvSyncServer.cs`, wired in `App.xaml.cs` (updated when `IsStreaming`, the delay or the video trim change).
- `GET http://127.0.0.1:47321/av-sync` -> `{"streaming":true,"delayMs":853}`; `delayMs = playout delay + LatencyBudget.SystemLatencyMs (93, the existing estimate behind the video launcher; the brief said ~80) + VideoTrimMs`, clamped 0..10000. The tray's *Picture waits N ms* is the same number.
- Listens **only while streaming** (no port otherwise); loopback only (`IPAddress.Loopback`); GET/HEAD on `/av-sync` only; `Host` must be `127.0.0.1:<port>` or `localhost:<port>` (DNS-rebinding guard); **no CORS headers**, so web pages cannot read it, the extension can through its host permission. Bind failure (port taken) is logged once and ignored.
- Tests `tests/Kolonka.Tests/AvSyncServerTests.cs` (8): closed until streaming and closed again after, JSON body, no CORS header, loopback bind, Host check, paths/methods, clamping/NaN, port-in-use.

## Extension (`browser-extension/extension/`, Manifest V3)
- **Off by default.** The toolbar popup has the switch. Off = no content script is registered anywhere, no request goes to Kolonka [measured: 0 requests while Kolonka streamed].
- **Sites.** `optional_host_permissions: */*`, nothing granted at install. The user grants sites in the popup ("Allow on this site") or the options page ("Allow YouTube and Twitch", or any host); each grant is Chrome's own permission prompt. Scripts are registered with `chrome.scripting` for exactly the granted sites. Not granted = nothing injected [measured].
- **Active only while Kolonka streams.** The service worker polls `/av-sync`; not reachable or `streaming:false` => delay 0, hook inert [measured: lead equals baseline].
- **Permissions in the manifest:** `storage`, `scripting`, `activeTab` (to read the active tab's URL in the popup), host `http://127.0.0.1/*` (the only way for the service worker to read Kolonka's reply without CORS). No `tabs`, no `<all_urls>`, no page-content reading; the page hook only sees MSE calls.
- Files: `inject.js` (MAIN world hook), `bridge.js` (relays the delay by `postMessage`), `workers-flag.js`, `background.js`, `popup.*`, `options.*`.

### The defect from the prototype: first `delay` seconds lost after start/seek
Cause: with the audio placed `delay` earlier, the sound of the first `delay` after a seek to T would have to play before T.
- **Seek / resume at T > 0: fixed by a pre-roll.** After a user seek the hook sets `currentTime` back by `delay` when the page's video and audio are buffered that far (never earlier than the buffer start). The picture runs `delay` of silent lead-in, then picture and sound are together from T and nothing is clipped [measured: seek to 15.5 s with 800 ms, first beep heard after the seek is content second 16 = nothing lost; without the pre-roll it was 17]. In real players the buffer usually starts at a segment boundary before T, so the pre-roll can be partial. The page sees one extra `seeking`/`seeked` pair. Pause/resume loses nothing (sound already in the AirPlay pipe is the sound it needs).
- **Very first start at T=0: not recoverable.** Nothing exists before position 0, the first `delay` of sound at the start of a stream (0.85 s at the default) is not heard [measured: 1 beep lost at 500 ms, 2 at 2000 ms]. A hold (pausing the page) cannot recover it, only hides the silent picture. This is the price of fixing sync without waiting; the popup does not hide it.

### Delay changes mid-stream
New delay applies to audio appended from then on; what is already buffered keeps the old shift. [measured, 0 -> 600 ms and back with 2.5 s buffer ahead]: the shift flips after the buffer drains (~3 s), with one skip (increase) or repeat (decrease) of about the change at the seam. The popup shows "reload for exact sync". Kolonka's delay normally only changes when the user edits it.

### MSE in workers
Twitch runs MSE in a **blob Worker** and sets `video.srcObject = MediaSource.handle`; a main-thread-only hook sees nothing there [measured on twitch.tv front page: 0 audio buffers on the main thread]. So the option "hook MSE in Web Workers" is **on by default**: a classic **blob** worker (`new Worker(blobUrl)`) is wrapped by a blob that runs the same hook first and then `importScripts` a private copy of the page's script (delay reaches it over a `BroadcastChannel`). Workers loaded from an ordinary URL and module workers are left alone, so a player that uses them is not shifted. With it, Twitch's audio buffer was found and shifted (288 appends at 800 ms in 15 s) and playback kept running [measured, muted, no listener; sync itself not measurable without the HomePod]. Risk: a wrapped worker has a different blob `self.location`; the option can be turned off in the options page. YouTube created no worker and uses a main-thread MediaSource [measured on one video, 12 s].
Also: audio and video in **one** buffer cannot be separated (reported in the popup); `sequence` mode buffers are left alone.

## Measured (real Chrome 156 on Windows, `browser-extension/test/run-test.py`; local MSE page, 720p30, silent, flash + 1 kHz beep every second; lead = how much earlier the beep plays than the flash, baseline about -40 ms is the container offset)
| case | result |
|---|---|
| extension installed, default OFF, Kolonka streaming 800 ms | not hooked, lead at baseline, **0 requests to Kolonka** |
| ON, Kolonka not streaming | hooked but inert, lead at baseline |
| ON, streaming, site not granted | not hooked, lead at baseline |
| ON, 500 ms | lead 467 ms (+45 baseline = 512), stdev 2.4 ms |
| ON, 2000 ms | lead 1972 ms (=2017), stdev 2.3 ms, 0 dropped / 900 frames |
| MSE in worker, 800 ms, worker hook on | shifted, lead 762 ms (=807) |
| seek 15.5 s, 800 ms | nothing lost (pre-roll), 1 rewind |
| 0 -> 600 -> 0 ms mid-stream | follows after ~3-4 s, one skip/repeat at each seam |
Mechanism error is within about +/-15 ms with ~2 ms jitter. **Not measured:** the acoustic end-to-end through Kolonka and the HomePod, 1080p/GPU/CPU use, Edge, Netflix/DRM and other real sites' behaviour (only the muted attach/playback smoke on YouTube and Twitch, `test/site-smoke.py`).

## Install, and what Chrome shows
Load unpacked (no store): Chrome -> `chrome://extensions` -> **Developer mode** on -> **Load unpacked** -> `browser-extension/extension`. Edge: `edge://extensions` the same way. Then pin the icon, open it, switch **Enabled** on, open YouTube, click **Allow on this site** (or use *Sites & settings*), reload the tab, start Kolonka streaming.
- **At install:** an unpacked extension gets **no permission dialog**. [not verified by clicking: automation loaded it over CDP, which also shows no banner] What is known from Chrome's behaviour: unpacked/developer-mode extensions show a **"Disable developer mode extensions" bubble each time Chrome starts** (Windows/Mac), and Chrome may offer to remove them; branded Chrome 137+ no longer honours `--load-extension` on the command line, only this UI (or enterprise policy). A Web Store install would show a permission list built from `host_permissions`, probably one line about 127.0.0.1; `storage`, `scripting` and `activeTab` have no warning. Not tested.
- **When the user allows a site:** Chrome's native prompt (read and change data on that site) appears; the exact wording was not seen because automation cannot click it. Granted sites can be removed in the options page or in `chrome://extensions` -> Details -> Site access.
- Chrome's Local Network Access check did not block the service worker's fetch to the real C# server on 127.0.0.1 in Chrome 156 [measured with `AvSyncServer` on a test port]. A page-origin fetch to the endpoint crashed the automated tab, so "pages cannot read it" rests on the unit-tested absence of CORS headers, not on a browser test.
- Distribution options: unpacked (above); or Chrome Web Store unlisted (one-off developer fee and review, not done).

## Testing
```
powershell -File browser-extension/test/testpage/make-media.ps1      # needs ffmpeg, once
uv run --python 3.12 --with playwright python browser-extension/test/run-test.py [baseline defaultoff notstreaming nosite d500 d2000 change seek seekflush worker workeroff]
uv run --python 3.12 --with playwright python browser-extension/test/site-smoke.py "https://www.youtube.com/watch?v=<id>" "*://*.youtube.com/*" 800 [workers]
```
Real branded Chrome is driven with `Extensions.loadUnpacked` over CDP (`--enable-unsafe-extension-debugging`) in a throwaway profile; `KOLONKA_TEST_CHANNEL=msedge` for Edge (not run). The harness uses a stub on port 47399 and the extension's test-only `devAllowLocal` flag to include the 127.0.0.1 test page. The Playwright-bundled Chromium 140/156 builds do not start on this PC (side-by-side error), hence branded Chrome.

## Limits
Audio ends `delay` before video (some pages show "ended" late); `remove()`/`buffered` on audio buffers are in the shifted timeline; no effect on non-MSE playback (use the VLC/mpv launcher); only Chromium-based browsers (Firefox untested); real sync still needs the 93 ms system estimate checked by ear and trimmed with *Video sync trim*.

## In the app: Settings -> "Browser sync" tab, and packaging
- Settings is now three tabs: **General** (autostart, speaker timing), **Browser sync**, **Log** (the popup's log link opens it). Browser sync shows a status card (green ready / amber waiting for a speaker / red cannot start, e.g. port taken), the four set-up steps with buttons (open Chrome or Edge extensions page, open/copy the extension folder) and the *Video sync trim* field. `ExtensionLocator` finds the folder next to `Kolonka.exe` or, in a checkout, `browser-extension\extension`.
- `scripts\build-release.ps1` now stages the extension into the zip and the installer (`<app>\browser-extension\extension`) and also writes `Kolonka-AV-Sync-Extension-<version>.zip`. Build next to a running copy with `-OutputDir artifacts-avsync`.
- Verified: build, 252 tests, the release build produced, the published `Kolonka.exe` starts and the extension folder is beside it. **Not verified:** the new tab was not looked at on screen (XAML compiles, theme keys exist in both themes); the installer was built but not run.
