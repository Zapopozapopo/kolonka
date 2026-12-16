# Phase 6 handoff: Tray UI

**Result: `dotnet run --project src/Kolonka.App` starts a tray-only app (no main window). Left-click the tray icon (or launch a second copy) for a popup with the discovered AirPlay 2 speakers, a switch + volume per speaker, master volume, status text and an Audio section (capture source, latency, silence behaviour). Right-click gives Open / Settings / Quit. Verified live against the owner's HomePod mini (see below).**

## Architecture
- `src/Kolonka.AppCore` (new, `net8.0`, CommunityToolkit.Mvvm 8.3.2, MIT): everything testable without WPF.
  - `Settings/`: `AppSettings` (+ `DeviceSettings`, `SilenceMode`), `JsonSettingsStore` (atomic write, never throws on load: missing file gives defaults, corrupt file is moved to `.bad`, unknown fields ignored, unknown enum text falls back to the default, values clamped by `Sanitize()`), `SettingsService` (live object, 400 ms debounced save, `Flush()` on exit).
  - `Services/Interfaces.cs`: `IReceiverService` (connect/disconnect/volume/master/offset/`ConfigureAsync`, events `ReceiverChanged`, `DeviceFailed`, `AudioStatus`), `IAudioDeviceProvider`, `IAutostartService`, `INotifier`, `IUiDispatcher`.
  - `ReceiverService`: real `IReceiverService`. Owns the `StreamGroup`, the capture source and the encode/send pump, created on the first connect and torn down when the last receiver disconnects (**no capture while nothing is on**). Changing the source restarts capture; changing latency rebuilds the group and reconnects (latency is fixed per group); silence mode `PauseWhenSilent` stops sending frames after the silence timeout (the shared timeline resyncs on resume), applied live.
  - `ToneSource`: 440 Hz test tone as an `IAudioSource` (source id `kolonka:test-tone`, "Test tone (diagnostic)" in the picker).
  - `RegistryAutostartService`: HKCU `Run` value; key path and value name are constructor parameters (tests use a temp key).
  - `LogBuffer`: last 500 lines in memory, also appended to `<data dir>\kolonka.log` (truncated at 1 MB on start).
  - `ViewModels/AppViewModel` + `DeviceViewModel`: device list reconciliation from `IDeviceDiscovery` (only `CanStreamWithoutInteraction`, group-collapsed), serialised operation chain (`WhenIdleAsync()`), toggle/volume/offset, auto-connect, error toasts, source list, summary, `IsStreaming`.
- `src/Kolonka.App` (WPF + WinForms `NotifyIcon`, `net8.0-windows`, assembly `Kolonka.exe`): `App.xaml.cs` (single instance via named mutex + event, startup, quit), `TrayController` (icon, tooltip, balloon notifications = `INotifier`), `PopupWindow`, `SettingsWindow` (General, per-speaker offsets, log with Copy), `IconFactory` (speaker icon drawn with GDI+, light/dark glyph for the taskbar theme, green dot while streaming), `Platform.cs` (theme from `AppsUseLightTheme`, DWM rounded corners / dark title bar, dispatcher), `Themes/Light|Dark|Styles.xaml` (swapped on Windows theme change; custom switch/slider/combo templates).
- No new tray dependency: WinForms `NotifyIcon` is part of the framework.

## Behaviour
- Settings file: `%APPDATA%\Kolonka\settings.json` (override with `--data-dir <dir>`; used for testing). Remembers per speaker: enabled, volume (default 15 %), offset; master volume, source id (null = system default output, followed when it changes), latency (default 2 s), silence mode, launch-at-login, auto-connect on start, start minimized.
- Auto-connect: speakers that were on when the app last ran reconnect once when first discovered (if "reconnect" is enabled). A failed auto-connect shows an error and keeps the remembered intent; a failed manual connect clears it.
- Reconnects are automatic (Phase 4/5). A toast appears only if a speaker stays in "reconnecting" for 10 s.
- Launch at login reads the registry as the truth (removing it in Task Manager is respected). Default off.
- Quit: popup closes, `StreamGroup` disposed (TEARDOWN of every receiver), capture released, settings flushed, tray icon removed. Also on Windows session end.
- Command line: `--show` opens the popup at start, `--data-dir`.

## Verification
- `dotnet build`: 0 warnings, 0 errors. `dotnet test`: 130 tests pass (34 new in `tests/Kolonka.Tests/AppTests.cs`): settings defaults/round trip/old-file migration/corrupt file/clamping/debounce/save failure, log ring buffer, real registry toggle on a temp key (cleaned up), view model flows with fakes (live discovery, PIN devices hidden, connect/disconnect, failure revert and toast, quick on/off ordering, reconnect toast once and not for short blips, service-side failure, volume/offset/master forwarding, auto-connect once, remembered-intent rules, source/latency/silence push, source list, launch-at-login success/failure/registry truth, log text, shutdown flush), `ReceiverService` not capturing when connect fails, `ToneSource` pacing/timestamps.
- Live (owner's PC, HomePod mini, isolated data dir, test-tone source, volume 15-17 %): process starts with no window; tray icon created (no error; I did not independently inspect the notification area); discovery found the HomePod within ~10 s; the popup rendered in dark mode (screenshot cropped to the popup); toggling the switch through UI Automation connected (status "Connected", summary "Streaming to 1 device", RTSP all 200, feedback every 2 s), toggling off sent TEARDOWN and stopped capture, on again reconnected; second launch focused the first instance (one process); Quit via the button sent TEARDOWN, exited the process and saved `settings.json`; a restart auto-connected the remembered speaker. The launch-at-login registry value was not created (checked).
- NOT verified: that sound was audible (no ears; the owner's Phase 4 listening test covered the same protocol path); WASAPI loopback source inside the app (same `WasapiLoopbackSource` as the CLI, but the app run used the test tone); left-click on the real tray icon and the balloon toasts (popup shown via second launch/`--show`); light theme look; high-DPI / multi-monitor placement; the source/latency/silence combos were not clicked live (view-model tested only).

## Open issues
- Tray icon may be hidden in the overflow flyout until the user pins it (Windows decides).
- Popup deactivation closes it, so screenshotting/automation needs it freshly shown (launch a second copy).
- `Kolonka.App` was never committed before: the repo `.gitignore` has `*.app`, which also matched `src/Kolonka.App/`; this phase adds `!src/Kolonka.App/`.
- First-connect failure is not retried in the background (single attempt, then error state); a speaker that is asleep at login needs a manual toggle.
- No application `.ico`/exe icon resource (icons are drawn at runtime); no installer or firewall rule yet (Phase 7: `scripts/allow-firewall.ps1 -Exe ...Kolonka.exe`; the first run did not hit a firewall block here).
- ComboBox/Slider/Switch are custom templates; other controls (TextBox, Expander header) use stock templates and look slightly off in dark mode.
- Silence timeout (30 s) has no UI, only the JSON field.
- Offsets edited in Settings take effect on the next sync packet (~1 s); only one HomePod exists, so multi-room behaviour in the UI is untested on hardware.

## Follow-up (fixes after review)
**Fixed**
- Auto-connect at start now retries a speaker that is asleep or not yet reachable (3 attempts, 4 s apart; manual toggles still try once). A speaker that comes up within ~8 s no longer needs a manual toggle. Unit tested (fails twice, then connects, no toast).
- Silence timeout now has a UI (10 s / 30 s / 1 min / 5 min, enabled only in "Pause sending while silent" mode).
- Capture level: `IReceiverService.CaptureLevel` (decaying peak), a level bar in the popup's Audio section (polled every 150 ms while the popup is visible), and a log line every 5 s with the peak in dBFS while streaming. 133 tests pass.
- Loopback verified inside the app: default-output capture (not the test tone) with the HomePod connected at 12 %: the log shows non-silent peaks of -3 to -13 dBFS every 5 s. Caveat: audio was already playing on the PC (a browser stream), so a tone I played via `System.Media.SoundPlayer` could not be separated from it; what is proven is "the app captures the default output and streams it, RTSP all 200", not the tone specifically. Quit afterwards sent TEARDOWN, process exited, no autostart value created.

**Remaining (needs the owner or later phases)**
- Hearing the result (tone and loopback) on the HomePod; light theme and high-DPI look; real tray left-click and balloon toasts; the level bar and the new combo boxes were not seen live (UI Automation cannot see inside the collapsed Audio expander).
- Tray overflow pinning, exe/installer icon, firewall rule and installer: Phase 7. Stock TextBox/Expander header styling in dark mode. Multi-speaker behaviour (one HomePod only).
- CLAUDE.md status line was not touched in this follow-up (the Phase 6 line from the first commit still applies).
