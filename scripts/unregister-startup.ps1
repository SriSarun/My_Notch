<#
.SYNOPSIS
    Removes the "MyNotch AutoStart" Task Scheduler task and the Startup folder shortcut
    (disables auto-start at logon).
#>
[CmdletBinding()]
param(
    [string]$TaskName = 'MyNotch AutoStart'
)

$ErrorActionPreference = 'Stop'

$logDir = Join-Path $env:LOCALAPPDATA 'MyNotch\logs'
$logPath = Join-Path $logDir 'startup.log'
function Write-SetupLog {
    param([string]$Message)
    $line = '{0}  [unregister] {1}' -f (Get-Date).ToString('yyyy-MM-dd HH:mm:ss.fff'), $Message
    try {
        if (-not (Test-Path -LiteralPath $logDir)) {
            New-Item -ItemType Directory -Path $logDir -Force | Out-Null
        }
        Add-Content -LiteralPath $logPath -Value $line -Encoding UTF8
    } catch { }
    Write-Host $Message
}

$task = Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
if ($null -eq $task) {
    Write-SetupLog "Scheduled task '$TaskName' is not registered. Nothing to remove."
} else {
    Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false
    Write-SetupLog "Removed scheduled task '$TaskName'."
}

$startupShortcut = Join-Path ([Environment]::GetFolderPath('Startup')) 'MyNotch.lnk'
if (Test-Path -LiteralPath $startupShortcut) {
    Remove-Item -LiteralPath $startupShortcut -Force
    Write-SetupLog "Removed Startup folder shortcut: $startupShortcut"
}
$startupDir = [Environment]::GetFolderPath('Startup')
if ($startupDir -and (Test-Path -LiteralPath $startupDir)) {
    foreach ($lnk in @(Get-ChildItem -LiteralPath $startupDir -Filter 'MyNotch*.lnk' -ErrorAction SilentlyContinue)) {
        try { Remove-Item -LiteralPath $lnk.FullName -Force -ErrorAction Stop; Write-SetupLog "Removed Startup shortcut: $($lnk.FullName)" } catch { }
    }
}
# Legacy HKCU Run value (some older builds wrote it) - clear it so logon has one launcher only.
try {
    $run = Get-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'MyNotch' -ErrorAction SilentlyContinue
    if ($null -ne $run) {
        Remove-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'MyNotch' -Force -ErrorAction SilentlyContinue
        Write-SetupLog 'Removed legacy HKCU Run value: MyNotch'
    }
} catch { }

Write-SetupLog 'MyNotch will no longer auto-start at logon.'
