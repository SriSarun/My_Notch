<#
.SYNOPSIS
    Registers the "MyNotch AutoStart" Task Scheduler task to start MyNotch at logon.

.DESCRIPTION
    Creates/updates a per-user scheduled task triggered "At log on" that launches
    scripts/start-mynotch.ps1 hidden. That wrapper waits 10 minutes before starting
    %LOCALAPPDATA%\MyNotch\app\MyNotch.exe if no instance is already running.
#>
[CmdletBinding()]
param(
    [string]$TaskName = 'MyNotch AutoStart'
)

$ErrorActionPreference = 'Stop'

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$wrapper = Join-Path $scriptDir 'start-mynotch.ps1'
if (-not (Test-Path -LiteralPath $wrapper)) {
    throw "Wrapper script not found: '$wrapper'"
}

$userId = [System.Security.Principal.WindowsIdentity]::GetCurrent().Name
$powershellExe = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'

$action = New-ScheduledTaskAction -Execute $powershellExe `
    -Argument "-NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File `"$wrapper`""

$trigger = New-ScheduledTaskTrigger -AtLogOn -User $userId

$principal = New-ScheduledTaskPrincipal -UserId $userId -LogonType Interactive -RunLevel Limited

$settings = New-ScheduledTaskSettingsSet `
    -AllowStartIfOnBatteries `
    -DontStopIfGoingOnBatteries `
    -StartWhenAvailable `
    -MultipleInstances IgnoreNew `
    -ExecutionTimeLimit ([TimeSpan]::FromHours(1))

Register-ScheduledTask -TaskName $TaskName `
    -Action $action `
    -Trigger $trigger `
    -Principal $principal `
    -Settings $settings `
    -Description 'Starts MyNotch 10 minutes after logon (hidden wrapper, single-instance safe).' `
    -Force | Out-Null

Write-Host "Registered scheduled task '$TaskName' for user '$userId'."
Write-Host "Trigger: At log on -> powershell.exe -File `"$wrapper`" (hidden, waits 10 min)."
Write-Host "To remove later: powershell -NoProfile -ExecutionPolicy Bypass -File `"$(Join-Path $scriptDir 'unregister-startup.ps1')`""
