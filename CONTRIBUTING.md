# Contributing to Kolonka

Thanks for helping! Kolonka is a small project; clear bug reports and tested receivers are as valuable as code.

## Scope
- AirPlay 2 receivers only. AirPlay 1 / RAOP support is deliberately out of scope.
- Windows tray app. Windows-only code stays in `Kolonka.App` and `Kolonka.Audio`; `Kolonka.Core` and `Kolonka.AppCore` must stay free of UI and audio-device code so they are unit-testable.

## Setup
```powershell
powershell -ExecutionPolicy Bypass -File scripts\setup-dev.ps1   # .NET 8 SDK, git, Inno Setup, ... via winget
dotnet build
dotnet test
```
Layout: `src/Kolonka.Core` (protocol), `Kolonka.Audio` (capture, encoding), `Kolonka.AppCore` (view models, services), `Kolonka.App` (WPF), `Kolonka.Cli` (diagnostics), `tests/Kolonka.Tests` (xUnit), `docs/` (protocol notes and per-phase hand-overs). Start with `docs/PHASES.md`, `docs/RECON.md` and the newest `docs/PHASE-N.md`.

Useful tools: `kolonka list`, `pair-test`, `play --tone`, `bench` (CPU of the send path), `soak --fake` (leak/CPU soak without hardware). Keep live listening tests quiet (10-15 % volume) and short.

## Rules that matter
1. **Clean-room.** Do not copy code, comments, strings or structure from GPL/LGPL projects (shairport-sync, OwnTone, ...) or from closed-source programs. Reading them to understand a protocol is fine, but write the code yourself and record the source under "Referenced for understanding" in `docs/CREDITS.md`.
2. **Dependencies must be MIT, Apache-2.0 or BSD** (or similar permissive). Add every new package (and its transitive packages) to `docs/CREDITS.md` and `THIRD-PARTY-NOTICES.txt`.
3. **No personal data in the repo, issues or logs you paste:** no device names, IP/MAC addresses, device IDs, pairing keys or packet captures (`captures/` and `*.pcap*` are gitignored). Test fixtures use made-up values (`192.0.2.x`, `AA:BB:CC:DD:EE:FF`).
4. **Tests.** New behaviour comes with xUnit tests; protocol code uses fake receivers/links (see `GroupTests`, `Phase7Tests`). Say in the PR what you could only verify on hardware, and which receiver model and firmware.
5. **Respect users' ears.** Anything that plays audio defaults to a low volume.
6. No AirPlay/Apple logos or artwork.

## Pull requests
- One topic per PR; keep `dotnet build` free of warnings and `dotnet test` green (CI runs both on Windows).
- Describe what changed, why, and how you tested it (unit tests, which hardware).
- Match the surrounding style (nullable enabled, small classes, comments explain *why*).

## Reporting bugs
Include: Kolonka version, Windows version, receiver model and firmware (e.g. `AudioAccessory5,1`, OS 27.2), what you expected, what happened, and the relevant lines from `%APPDATA%\Kolonka\logs\kolonka.log` (device names and IPs removed).

## Releasing (maintainers)
1. Update `<Version>` in `Directory.Build.props` and the notes in `docs/`.
2. `powershell -ExecutionPolicy Bypass -File scripts\build-release.ps1` locally to check the installer, portable zip and checksums in `artifacts\`.
3. Tag `vX.Y.Z` and push the tag; `.github/workflows/release.yml` builds and attaches the artifacts to a GitHub release.
4. Executables are not code-signed yet.

By contributing you agree that your contribution is licensed under the MIT License.
