<#
.SYNOPSIS
    Hidden logon wrapper that waits 10 minutes, then starts MyNotch if no instance is running.

.DESCRIPTION
    Invoked by the "MyNotch AutoStart" Task Scheduler task.
    The 10-minute delay is intentional (startup delay rule); do not remove Start-Sleep.
#>
$ErrorActionPreference = 'SilentlyContinue'

# Strict 10-minute startup delay.
Start-Sleep -Seconds 600

$exePath = Join-Path $env:LOCALAPPDATA 'MyNotch\app\MyNotch.exe'

if (-not (Test-Path -LiteralPath $exePath)) {
    exit 0
}

# Respect the single-instance mutex: only start if nothing named MyNotch is running.
if (@(Get-Process -Name 'MyNotch' -ErrorAction SilentlyContinue).Count -gt 0) {
    exit 0
}

Start-Process -FilePath $exePath -WorkingDirectory (Split-Path -Parent $exePath)
exit 0
