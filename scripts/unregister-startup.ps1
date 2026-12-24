<#
.SYNOPSIS
    Removes the "MyNotch AutoStart" Task Scheduler task (disables auto-start at logon).
#>
[CmdletBinding()]
param(
    [string]$TaskName = 'MyNotch AutoStart'
)

$ErrorActionPreference = 'Stop'

$task = Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
if ($null -eq $task) {
    Write-Host "Scheduled task '$TaskName' is not registered. Nothing to remove."
    return
}

Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false
Write-Host "Removed scheduled task '$TaskName'. MyNotch will no longer auto-start at logon."
