# Idempotent dev-environment setup for Kolonka (Windows "brew bundle").
# Usage: powershell -ExecutionPolicy Bypass -File scripts\setup-dev.ps1
$ErrorActionPreference = 'Continue'

$packages = @(
    @{ Id = 'Microsoft.DotNet.SDK.8';          Check = 'dotnet' },
    @{ Id = 'Git.Git';                         Check = 'git' },
    @{ Id = 'GitHub.cli';                      Check = 'gh' },
    @{ Id = 'astral-sh.uv';                    Check = 'uv' },
    @{ Id = 'WiresharkFoundation.Wireshark';   Check = 'tshark' },
    @{ Id = 'Microsoft.VisualStudioCode';      Check = 'code' },
    @{ Id = 'JRSoftware.InnoSetup';            Check = 'iscc' }   # installer compiler used by build-release.ps1
)

foreach ($p in $packages) {
    $listed = winget list --id $p.Id --exact --accept-source-agreements 2>$null | Select-String $p.Id
    if ($listed) { Write-Host "[ok]      $($p.Id)"; continue }
    Write-Host "[install] $($p.Id)"
    winget install --id $p.Id --exact --silent --accept-package-agreements --accept-source-agreements
}

# Refresh PATH for this session so versions can be printed.
$env:Path = [Environment]::GetEnvironmentVariable('Path','Machine') + ';' + [Environment]::GetEnvironmentVariable('Path','User')
Write-Host "`n--- versions ---"
dotnet --list-sdks
git --version
gh --version | Select-Object -First 1
uv --version
