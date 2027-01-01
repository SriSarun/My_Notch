<#
.SYNOPSIS
    Publishes MyNotch (Release, win-x64, framework-dependent) to %LOCALAPPDATA%\MyNotch\app,
    syncs auto-start (Task Scheduler + shortcuts) to that exact exe, and relaunches it.

.DESCRIPTION
    - Gracefully closes any running MyNotch.exe before replacing files.
    - Replaces the install directory cleanly (stale files from older builds are removed).
    - Never touches %APPDATA%\MyNotch (clipboard history, alarms, settings, reminders, caches).
    - Writes a build/version stamp to %LOCALAPPDATA%\MyNotch\app\version.json.
    - Verifies the "MyNotch AutoStart" scheduled task (and Start Menu / Startup shortcuts) point
      to the installed exe/wrapper in %LOCALAPPDATA%\MyNotch\app, re-registering when needed.
    - Flags (and removes) duplicate MyNotch.exe copies / shortcuts that could launch an old
      binary at logon or reboot.
    - Starts %LOCALAPPDATA%\MyNotch\app\MyNotch.exe after a successful publish, unless -NoStart.

.PARAMETER NoStart
    Publish only; do not relaunch MyNotch.exe.

.PARAMETER RepoRoot
    Repository root. Defaults to the parent folder of this script.

.PARAMETER SkipStartupSync
    Do not verify/re-register the Task Scheduler auto-start task and shortcuts.
#>
[CmdletBinding()]
param(
    [switch]$NoStart,
    [string]$RepoRoot = '',
    [switch]$SkipStartupSync
)

$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($RepoRoot)) {
    $RepoRoot = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
}

$installDir = Join-Path $env:LOCALAPPDATA 'MyNotch\app'
$exePath    = Join-Path $installDir 'MyNotch.exe'
$project    = Join-Path $RepoRoot 'MyNotch.csproj'
$logDir     = Join-Path $env:LOCALAPPDATA 'MyNotch\logs'
$logPath    = Join-Path $logDir 'startup.log'
$taskName   = 'MyNotch AutoStart'

if (-not (Test-Path -LiteralPath $project)) {
    throw "MyNotch.csproj not found at '$project'. Run this script from the repository."
}

function Write-PublishLog {
    param([string]$Message)
    $line = '{0}  [publish] {1}' -f (Get-Date).ToString('yyyy-MM-dd HH:mm:ss.fff'), $Message
    try {
        if (-not (Test-Path -LiteralPath $logDir)) {
            New-Item -ItemType Directory -Path $logDir -Force | Out-Null
        }
        Add-Content -LiteralPath $logPath -Value $line -Encoding UTF8
    } catch { }
    Write-Host $Message
}

function Stop-MyNotchGracefully {
    param([int]$TimeoutSeconds = 5)

    $procs = @(Get-Process -Name 'MyNotch' -ErrorAction SilentlyContinue)
    if ($procs.Count -eq 0) {
        Write-Host 'MyNotch is not running.'
        return
    }

    Write-Host "Closing $($procs.Count) running MyNotch instance(s) gracefully..."
    $closeRequested = $false
    foreach ($p in $procs) {
        try {
            if ($p.MainWindowHandle -ne [IntPtr]::Zero) {
                [void]$p.CloseMainWindow()
                $closeRequested = $true
            }
        }
        catch {
            Write-Warning "CloseMainWindow failed for PID $($p.Id): $($_.Exception.Message)"
        }
    }

    if (-not $closeRequested) {
        Write-Host 'No visible main window to close (tray/background instance); terminating process.'
        foreach ($p in $procs) {
            try { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } catch { }
        }
        Start-Sleep -Milliseconds 500
        return
    }

    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        $remaining = @(Get-Process -Name 'MyNotch' -ErrorAction SilentlyContinue)
        if ($remaining.Count -eq 0) { return }
        Start-Sleep -Milliseconds 250
    }

    $remaining = @(Get-Process -Name 'MyNotch' -ErrorAction SilentlyContinue)
    if ($remaining.Count -gt 0) {
        Write-Warning "MyNotch did not exit within $TimeoutSeconds seconds; forcing termination."
        foreach ($p in $remaining) {
            try { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } catch { }
        }
        Start-Sleep -Milliseconds 500
    }
}

function Test-MyNotchRunning {
    return @(Get-Process -Name 'MyNotch' -ErrorAction SilentlyContinue).Count -gt 0
}

Write-PublishLog "----- publish-mynotch invoked (RepoRoot=$RepoRoot) -----"
Write-PublishLog "Publishing MyNotch to '$installDir' ..."
Stop-MyNotchGracefully

# Clean the install directory (keep nothing from an older build) so a stale file can never be
# loaded. %APPDATA%\MyNotch (user data) is never touched.
if (Test-Path -LiteralPath $installDir) {
    Get-ChildItem -LiteralPath $installDir -Force | ForEach-Object {
        Remove-Item -LiteralPath $_.FullName -Recurse -Force -ErrorAction SilentlyContinue
    }
} else {
    New-Item -ItemType Directory -Path $installDir -Force | Out-Null
}

Push-Location $RepoRoot
try {
    & dotnet publish $project -c Release -r win-x64 --self-contained false -o $installDir
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed with exit code $LASTEXITCODE."
    }
}
finally {
    Pop-Location
}

if (-not (Test-Path -LiteralPath $exePath)) {
    throw "Publish completed but '$exePath' was not found."
}

# Build/version stamp: commit + UTC timestamp + exe hash, so the running process can be matched
# to this exact publish (StartupDiagnostics logs it at every launch).
$commit = ''
try { $commit = (& git -C $RepoRoot rev-parse --short HEAD 2>$null | Out-String).Trim() } catch { }
$stamp = (Get-Date).ToUniversalTime().ToString('yyyyMMdd-HHmmss')
$localVersion = if ($commit) { "local-$commit-$stamp" } else { "local-$stamp" }
$exeSha = (Get-FileHash -Algorithm SHA256 -LiteralPath $exePath).Hash.ToLowerInvariant()
$versionDoc = [ordered]@{
    version    = $localVersion
    commit     = $commit
    source     = 'local-publish'
    builtUtc   = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
    exePath    = $exePath
    exeSha256  = $exeSha
}
$versionDoc | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $installDir 'version.json') -Encoding UTF8
Write-PublishLog "Build stamp: version=$localVersion builtUtc=$($versionDoc.builtUtc) exeSha256=$exeSha"

# Keep the startup scripts next to the published exe so the logon task never depends on the repo.
foreach ($name in @('start-mynotch.ps1', 'register-startup.ps1', 'unregister-startup.ps1', 'dev-sync.ps1')) {
    $src = Join-Path $RepoRoot "scripts\$name"
    if (Test-Path -LiteralPath $src) {
        Copy-Item -LiteralPath $src -Destination (Join-Path $installDir $name) -Force
    }
}

# Verify Task Scheduler / shortcuts point at the installed exe, and flag duplicate copies.
if (-not $SkipStartupSync) {
    $regScript = Join-Path $installDir 'register-startup.ps1'
    $needsRegister = $false

    $task = Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
    if ($null -eq $task) {
        Write-PublishLog "Task Scheduler task '$taskName' is not registered; registering it."
        $needsRegister = $true
    } else {
        $actions = @($task.Actions | ForEach-Object { "$($_.Execute) $($_.Arguments)" })
        $taskPointsToInstall = $false
        foreach ($a in $actions) {
            if ($a -like "*$installDir*" -and $a -like '*start-mynotch.ps1*') { $taskPointsToInstall = $true }
        }
        if (-not $taskPointsToInstall) {
            Write-PublishLog "Task '$taskName' does NOT point at '$installDir\start-mynotch.ps1' ($($actions -join ' | ')); re-registering."
            $needsRegister = $true
        } else {
            Write-PublishLog "Task '$taskName' verified: points at '$installDir\start-mynotch.ps1'."
        }
    }

    $shell = New-Object -ComObject WScript.Shell
    $startMenuShortcut = Join-Path ([Environment]::GetFolderPath('Programs')) 'MyNotch.lnk'
    if (-not (Test-Path -LiteralPath $startMenuShortcut)) {
        Write-PublishLog 'Start Menu shortcut missing; registering.'
        $needsRegister = $true
    } else {
        $sc = $shell.CreateShortcut($startMenuShortcut)
        if ($sc.TargetPath -ne $exePath) {
            Write-PublishLog "Start Menu shortcut points at '$($sc.TargetPath)' instead of '$exePath'; registering."
            $needsRegister = $true
        }
    }

    $startupShortcut = Join-Path ([Environment]::GetFolderPath('Startup')) 'MyNotch.lnk'
    if (Test-Path -LiteralPath $startupShortcut) {
        # The Startup folder shortcut is never needed: it either uses -NoDelay (which fires
        # immediately at logon and races/duplicates the 20-second scheduled task) or points at
        # a stale binary. Remove it unconditionally so the task is the single logon launcher.
        Write-PublishLog "Removing Startup folder shortcut '$startupShortcut' (duplicate/immediate logon path)."
        try { Remove-Item -LiteralPath $startupShortcut -Force -ErrorAction Stop } catch {
            Write-PublishLog "Could not remove Startup shortcut: $($_.Exception.Message)"
        }
        $needsRegister = $true
    }

    if ($needsRegister -and (Test-Path -LiteralPath $regScript)) {
        $ps = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
        & $ps -NoProfile -ExecutionPolicy Bypass -File $regScript
        if ($LASTEXITCODE -ne 0) {
            Write-Warning "register-startup.ps1 exited with code $LASTEXITCODE."
        }
    }

    # Flag duplicate MyNotch.exe copies / shortcuts outside the install dir (e.g. a leftover
    # bin\Debug build or an old shortcut) that could launch an outdated binary at reboot.
    $exeName = 'MyNotch.exe'
    $searchRoots = @(
        [Environment]::GetFolderPath('Desktop'),
        [Environment]::GetFolderPath('Programs'),
        [Environment]::GetFolderPath('Startup'),
        [Environment]::GetFolderPath('CommonPrograms'),
        (Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs'),
        (Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\Startup'),
        (Join-Path $env:USERPROFILE 'Downloads')
    ) | Where-Object { $_ -and (Test-Path -LiteralPath $_) } | Select-Object -Unique

    $duplicates = @()
    # The repo's own build outputs (bin\/obj\) are compile artifacts, not logon launchers; skip them.
    $repoBinPrefix = (Join-Path $RepoRoot 'bin').TrimEnd('\') + '\'
    $repoObjPrefix = (Join-Path $RepoRoot 'obj').TrimEnd('\') + '\'
    foreach ($root in $searchRoots) {
        foreach ($f in @(Get-ChildItem -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue)) {
            if ($f.PSIsContainer) { continue }
            if ($f.FullName.StartsWith($repoBinPrefix, [System.StringComparison]::OrdinalIgnoreCase)) { continue }
            if ($f.FullName.StartsWith($repoObjPrefix, [System.StringComparison]::OrdinalIgnoreCase)) { continue }
            if ($f.Name -eq $exeName -and $f.FullName -ne $exePath) {
                $duplicates += $f.FullName
            } elseif ($f.Extension -eq '.lnk' -and $f.BaseName -like 'MyNotch*') {
                try {
                    $lnk = $shell.CreateShortcut($f.FullName)
                    if ($lnk.TargetPath -eq $exeName -or ($lnk.TargetPath -like '*\MyNotch.exe' -and $lnk.TargetPath -ne $exePath)) {
                        $duplicates += $f.FullName
                    }
                } catch { }
            }
        }
    }

    if ($duplicates.Count -gt 0) {
        foreach ($dup in $duplicates) {
            Write-PublishLog "DUPLICATE flagged: '$dup' (not the installed '$exePath')"
        }
        # Remove duplicate shortcuts so logon/reboot cannot launch an old binary. A duplicate exe
        # copy is reported (left on disk unless it is in a MyNotch shortcuts folder) so user files
        # are never deleted silently.
        foreach ($dup in $duplicates) {
            if ($dup -like '*.lnk') {
                try {
                    Remove-Item -LiteralPath $dup -Force -ErrorAction Stop
                    Write-PublishLog "Removed duplicate shortcut: '$dup'"
                } catch {
                    Write-PublishLog "Could not remove duplicate shortcut '$dup': $($_.Exception.Message)"
                }
            }
        }
    } else {
        Write-PublishLog 'No duplicate MyNotch.exe shortcuts/copies found in Desktop/Start Menu/Startup/Downloads.'
    }

    # Final check: Task Scheduler action must point at the installed wrapper/exe.
    $verifyTask = Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
    if ($null -ne $verifyTask) {
        $verifyAction = @($verifyTask.Actions | ForEach-Object { "$($_.Execute) $($_.Arguments)" }) -join ' | '
        Write-PublishLog "Task verification: $verifyAction"
    } else {
        Write-PublishLog "WARNING: Task '$taskName' is not registered (run scripts\register-startup.ps1)."
    }
}

Write-PublishLog "Publish succeeded: $exePath"

if ($NoStart) {
    Write-PublishLog 'Skipping launch (-NoStart).'
    return
}

if (Test-MyNotchRunning) {
    Write-PublishLog 'MyNotch is already running (single-instance mutex respected); not launching another.'
    return
}

Write-PublishLog 'Starting MyNotch...'
Start-Process -FilePath $exePath -WorkingDirectory $installDir
Write-PublishLog 'Done.'
