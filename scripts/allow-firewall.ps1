# Adds (or removes) the Windows Firewall rule that lets AirPlay 2 receivers reach Kolonka's UDP timing/control sockets.
# Needs Administrator. Idempotent: an existing rule for the same program is replaced. The installer runs this for the installed exe.
# Usage:  .\allow-firewall.ps1 -Exe "C:\Program Files\Kolonka\Kolonka.exe"
#         .\allow-firewall.ps1 -Exe "C:\Program Files\Kolonka\Kolonka.exe" -Remove
param(
    [Parameter(Mandatory)][string[]]$Exe,
    [switch]$Remove
)
$ErrorActionPreference = 'Stop'
# With -File, "a","b" arrives as the single string a,b (the installer passes several exes that way): split it.
$Exe = @($Exe | ForEach-Object { $_ -split ',' } | Where-Object { $_ })

$principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Error 'Run this script as Administrator.'
    exit 1
}

foreach ($path in $Exe) {
    $name = "Kolonka (AirPlay 2 timing/control) - $(Split-Path $path -Leaf)"
    Get-NetFirewallRule -DisplayName $name -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    if ($Remove) { Write-Host "removed rule: $name"; continue }
    # Only this exe, only UDP, only from the local subnet (the receivers); nothing is opened to the internet or to other subnets.
    New-NetFirewallRule -DisplayName $name -Direction Inbound -Action Allow -Protocol UDP -Program $path -Profile Any -RemoteAddress LocalSubnet | Out-Null
    Write-Host "added rule: $name -> $path"
}
