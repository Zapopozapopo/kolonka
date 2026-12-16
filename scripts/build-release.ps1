# Builds the release artifacts into artifacts\ (gitignored):
#   artifacts\Kolonka-Setup-<version>.exe         installer (Inno Setup)
#   artifacts\Kolonka-<version>-win-x64.zip       portable: Kolonka.exe + Kolonka.Cli.exe + licences + firewall script
#   artifacts\SHA256SUMS.txt
#   artifacts\stage\                              what goes into the zip / installer
# Usage: powershell -ExecutionPolicy Bypass -File scripts\build-release.ps1 [-Version 0.1.0] [-SkipTests] [-SkipInstaller] [-NoReadyToRun]
# Needs: .NET SDK 8, Inno Setup 6 for the installer (winget install JRSoftware.InnoSetup). Nothing is installed or run on this machine except the dev tools.
param(
    [string]$Version,
    [switch]$SkipTests,
    [switch]$SkipInstaller,
    [switch]$NoReadyToRun,
    # Output folder (default artifacts\). Use another one, e.g. -OutputDir artifacts-next, to leave a build that is currently running untouched.
    # Only artifacts* names: the folder is deleted before the build.
    [ValidatePattern('^artifacts[A-Za-z0-9_-]*$')]
    [string]$OutputDir = 'artifacts'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
Set-Location $root

function Run([string]$what, [scriptblock]$cmd) {
    Write-Host "`n==> $what" -ForegroundColor Cyan
    & $cmd
    if ($LASTEXITCODE -ne 0) { throw "$what failed (exit code $LASTEXITCODE)" }
}

# Version: parameter, else an exact git tag on HEAD (v1.2.3 -> 1.2.3), else the <Version> in Directory.Build.props.
if (-not $Version) {
    $tag = (cmd /c "git describe --tags --exact-match 2>nul")
    if ($LASTEXITCODE -eq 0 -and $tag -match '^v?(\d+\.\d+\.\d+(-[0-9A-Za-z.]+)?)$') { $Version = $Matches[1] }
}
if (-not $Version) {
    $Version = ([xml](Get-Content (Join-Path $root 'Directory.Build.props'))).Project.PropertyGroup.Version | Select-Object -First 1
}
if ($Version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.]+)?$') { throw "Bad version '$Version' (expected x.y.z)" }
Write-Host "Kolonka release build, version $Version"

$art = Join-Path $root $OutputDir
$stage = Join-Path $art 'stage'
$pub = Join-Path $art 'publish'
if (Test-Path $art) { Remove-Item $art -Recurse -Force }
New-Item -ItemType Directory -Force $stage, $pub | Out-Null

if (-not $SkipTests) {
    Run 'dotnet test' { dotnet test Kolonka.sln -c Release --nologo -v q }
}

$common = @('-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', "-p:Version=$Version",
            '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true')  # no in-exe compression: it keeps every assembly decompressed in private memory (measured 172 MB vs 22 MB private working set); the installer and zip compress anyway
if (-not $NoReadyToRun) { $common += '-p:PublishReadyToRun=true' }

Run 'publish Kolonka.exe (tray app)' { dotnet publish src/Kolonka.App @common -o (Join-Path $pub 'app') --nologo -v q }
Run 'publish Kolonka.Cli.exe (diagnostics CLI)' { dotnet publish src/Kolonka.Cli @common -p:EnableCompressionInSingleFile=true -o (Join-Path $pub 'cli') --nologo -v q }

# Stage the files that ship.
Copy-Item (Join-Path $pub 'app\Kolonka.exe') $stage
Copy-Item (Join-Path $pub 'cli\Kolonka.Cli.exe') $stage
Copy-Item LICENSE, THIRD-PARTY-NOTICES.txt, README.md $stage
New-Item -ItemType Directory -Force (Join-Path $stage 'scripts') | Out-Null
Copy-Item scripts\allow-firewall.ps1 (Join-Path $stage 'scripts')
# Browser A/V sync extension (unpacked, for chrome://extensions -> Load unpacked); Settings -> Browser sync points at this folder.
$extStage = Join-Path $stage 'browser-extension\extension'
New-Item -ItemType Directory -Force $extStage | Out-Null
Copy-Item 'browser-extension\extension\*' $extStage -Recurse
if (-not (Test-Path (Join-Path $extStage 'manifest.json'))) { throw 'extension was not staged' }

# Smoke test: the published CLI must run (prints usage) and the tray exe must exist with a sane size/version.
$cli = Join-Path $stage 'Kolonka.Cli.exe'
$out = & $cli --help 2>&1 | Out-String
if ($out -notmatch 'Usage: kolonka') { throw "Published CLI did not print usage:`n$out" }
$exe = Get-Item (Join-Path $stage 'Kolonka.exe')
Write-Host ("Kolonka.exe  {0:N1} MB, file version {1}" -f ($exe.Length / 1MB), $exe.VersionInfo.FileVersion)
Write-Host ("Kolonka.Cli.exe {0:N1} MB" -f ((Get-Item $cli).Length / 1MB))

# Portable zip
$zip = Join-Path $art "Kolonka-$Version-win-x64.zip"
Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip -CompressionLevel Optimal

# Extension on its own (unpack anywhere, then Load unpacked)
Compress-Archive -Path (Join-Path $extStage '*') -DestinationPath (Join-Path $art "Kolonka-AV-Sync-Extension-$Version.zip") -CompressionLevel Optimal

# Installer
if (-not $SkipInstaller) {
    $iscc = (Get-Command iscc -ErrorAction SilentlyContinue).Source
    if (-not $iscc) {
        $iscc = @("$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe", "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe") |
            Where-Object { Test-Path $_ } | Select-Object -First 1
    }
    if (-not $iscc) { throw 'Inno Setup not found. Install it with: winget install JRSoftware.InnoSetup  (or pass -SkipInstaller)' }
    Run 'Inno Setup' { & $iscc /Qp "/DAppVersion=$Version" "/DSourceDir=$stage" "/DOutputDir=$art" installer\kolonka.iss }
}

# Checksums
$sums = Get-ChildItem $art -File | Where-Object { $_.Extension -in '.exe', '.zip' } | ForEach-Object {
    "{0}  {1}" -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLower(), $_.Name
}
$sums | Set-Content (Join-Path $art 'SHA256SUMS.txt') -Encoding ascii

Write-Host "`nArtifacts:" -ForegroundColor Green
Get-ChildItem $art -File | ForEach-Object { Write-Host ("  {0,-40} {1,8:N1} MB" -f $_.Name, ($_.Length / 1MB)) }
