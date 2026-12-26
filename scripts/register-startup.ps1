<#
.SYNOPSIS
    Registers the "MyNotch AutoStart" Task Scheduler task to start MyNotch at logon.

.DESCRIPTION
    Creates/updates a per-user scheduled task triggered "At log on" for the current user
    that launches scripts/start-mynotch.ps1 hidden:

        powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File "<path>\start-mynotch.ps1"

    The wrapper waits 10 minutes (Start-Sleep -Seconds 600), respects the single-instance
    mutex, and logs to %LOCALAPPDATA%\MyNotch\logs\startup.log.

    Task settings:
      - Runs only when the current user is logged on (Interactive token, limited rights)
      - Runs on battery / AC (no AC-power restriction), stops only if the task itself is stopped
      - No execution time limit (the task may wait the full 10 minutes on a slow laptop boot)

    Also creates a Start Menu shortcut so MyNotch can be opened as a normal desktop app
    without waiting for the delayed auto-start. With -IncludeStartupShortcut, also creates/updates
    a shortcut in the user's Startup folder (shell:startup) pointing to start-mynotch.ps1 -NoDelay.

    The wrapper script is copied next to the published app (%LOCALAPPDATA%\MyNotch\app\start-mynotch.ps1)
    so the logon task never depends on the repository working tree, and the installed
    %LOCALAPPDATA%\MyNotch\app\MyNotch.exe is launched.

    Every step is logged to %LOCALAPPDATA%\MyNotch\logs\startup.log.
#>
[CmdletBinding()]
param(
    [string]$TaskName = 'MyNotch AutoStart',
    [switch]$NoShortcut,
    [switch]$IncludeStartupShortcut
)

$ErrorActionPreference = 'Stop'

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$sourceWrapper = Join-Path $scriptDir 'start-mynotch.ps1'
if (-not (Test-Path -LiteralPath $sourceWrapper)) {
    throw "Wrapper script not found: '$sourceWrapper'"
}

$installDir = Join-Path $env:LOCALAPPDATA 'MyNotch\app'
$exePath    = Join-Path $installDir 'MyNotch.exe'
$logDir     = Join-Path $env:LOCALAPPDATA 'MyNotch\logs'
$logPath    = Join-Path $logDir 'startup.log'

function Write-SetupLog {
    param([string]$Message)
    $line = '{0}  [register] {1}' -f (Get-Date).ToString('yyyy-MM-dd HH:mm:ss.fff'), $Message
    try {
        if (-not (Test-Path -LiteralPath $logDir)) {
            New-Item -ItemType Directory -Path $logDir -Force | Out-Null
        }
        Add-Content -LiteralPath $logPath -Value $line -Encoding UTF8
    } catch { }
    Write-Host $Message
}

Write-SetupLog '----- register-startup invoked -----'

if (-not (Test-Path -LiteralPath $installDir)) {
    New-Item -ItemType Directory -Path $installDir -Force | Out-Null
}

# Keep the wrapper next to the installed exe so the logon task does not depend on the repo folder.
$wrapper = Join-Path $installDir 'start-mynotch.ps1'
Copy-Item -LiteralPath $sourceWrapper -Destination $wrapper -Force
Write-SetupLog "Wrapper copied: $wrapper"

# Also keep the (un)register scripts next to the exe so the in-app Startup toggle works.
foreach ($name in @('register-startup.ps1', 'unregister-startup.ps1', 'start-mynotch.ps1')) {
    $src = Join-Path $scriptDir $name
    if (Test-Path -LiteralPath $src) {
        Copy-Item -LiteralPath $src -Destination (Join-Path $installDir $name) -Force
    }
}
Write-SetupLog "Exe path: $exePath (exists=$(Test-Path -LiteralPath $exePath))"

$userId = [System.Security.Principal.WindowsIdentity]::GetCurrent().Name
$powershellExe = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'

$arguments = "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$wrapper`""

# Task Scheduler COM API gives exact control over the settings New-ScheduledTaskSettingsSet
# cannot express (ExecutionTimeLimit PT0S, battery flags, kill-on-idle).
$service = New-Object -ComObject Schedule.Service
$service.Connect()
$folder = $service.GetFolder('\')
$task = $service.NewTask(0)

$task.RegistrationInfo.Description = 'Starts MyNotch 10 minutes after logon (hidden wrapper, single-instance safe).'
$task.RegistrationInfo.Author = $userId

# Run only when the current user is logged on (interactive token, no stored password, limited rights).
$task.Principal.UserId = $userId
$task.Principal.LogonType = 3          # TASK_LOGON_INTERACTIVE_TOKEN
$task.Principal.RunLevel = 0           # TASK_RUNLEVEL_LUA (least privilege)
$task.Principal.GroupId = ''
$task.Principal.DisplayName = ''

$action = $task.Actions.Create(0)      # TASK_ACTION_EXEC
$action.Path = $powershellExe
$action.Arguments = $arguments
$action.WorkingDirectory = $installDir

$trigger = $task.Triggers.Create(9)    # TASK_TRIGGER_LOGON
$trigger.UserId = $userId
$trigger.Enabled = $true

$settings = $task.Settings
$settings.Enabled = $true
$settings.StartWhenAvailable = $true
$settings.Hidden = $true
$settings.DisallowStartIfOnBatteries = $false   # no AC-power restriction
$settings.StopIfGoingOnBatteries = $false
$settings.ExecutionTimeLimit = 'PT0S'           # no execution time limit
$settings.MultipleInstances = 2                 # IgnoreNew
$settings.AllowHardTerminate = $true
$settings.RunOnlyIfIdle = $false
$settings.RunOnlyIfNetworkAvailable = $false
$settings.Priority = 7                          # TASK_PRIORITY_BELOW_NORMAL
$settings.IdleSettings.StopOnIdleEnd = $false
$settings.IdleSettings.RestartOnIdle = $false

$folder.RegisterTaskDefinition($TaskName, $task, 6, $userId, $null, 3, $null) | Out-Null

$registered = $folder.GetTask($TaskName)
Write-SetupLog "Registered scheduled task '$TaskName' for user '$userId' (state=$($registered.State))."
Write-SetupLog "Action:  $powershellExe $arguments"
Write-SetupLog "Trigger: At log on (current user, interactive) -> waits 10 min (Start-Sleep -Seconds 600)."
Write-SetupLog "Log:     $logPath"
Write-SetupLog 'Exit code: 0'

if (-not $NoShortcut) {
    if (Test-Path -LiteralPath $exePath) {
        $shell = New-Object -ComObject WScript.Shell
        $startMenu = [Environment]::GetFolderPath('Programs')
        $shortcutPath = Join-Path $startMenu 'MyNotch.lnk'
        $sc = $shell.CreateShortcut($shortcutPath)
        $sc.TargetPath = $exePath
        $sc.WorkingDirectory = $installDir
        $sc.Description = 'MyNotch desktop app'
        $sc.Save()
        Write-SetupLog "Start Menu shortcut: $shortcutPath"
    } else {
        Write-SetupLog "App not published yet ($exePath missing); skipping Start Menu shortcut. Run publish-mynotch.ps1 first."
    }
}

if ($IncludeStartupShortcut) {
    # Startup folder (shell:startup). Points to the hidden wrapper with -NoDelay so the
    # shortcut starts MyNotch immediately at logon (the wrapper itself is hidden).
    $startupDir = [Environment]::GetFolderPath('Startup')
    if (-not (Test-Path -LiteralPath $startupDir)) {
        New-Item -ItemType Directory -Path $startupDir -Force | Out-Null
    }
    $shell = New-Object -ComObject WScript.Shell
    $startupShortcut = Join-Path $startupDir 'MyNotch.lnk'
    $sc = $shell.CreateShortcut($startupShortcut)
    $sc.TargetPath = $powershellExe
    $sc.Arguments = "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$wrapper`" -NoDelay"
    $sc.WorkingDirectory = $installDir
    $sc.WindowStyle = 7   # Minimized (the wrapper is a console-less hidden PowerShell)
    $sc.Description = 'MyNotch auto-start at logon'
    $sc.Save()
    Write-SetupLog "Startup folder shortcut: $startupShortcut"
}

Write-Host "To remove later: powershell -NoProfile -ExecutionPolicy Bypass -File `"$(Join-Path $scriptDir 'unregister-startup.ps1')`""
