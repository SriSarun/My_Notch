<#
.SYNOPSIS
    Hidden logon wrapper that waits 20 seconds (default), then starts MyNotch if no instance is running.

.DESCRIPTION
    Invoked by the "MyNotch AutoStart" Task Scheduler task:
        powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File "<path>\start-mynotch.ps1"

    The 20-second delay (Start-Sleep -Seconds 20) is the default for a normal logon.
    Pass -NoDelay to start immediately (for testing).

    Respects the single-instance mutex (Local\MyNotch.SingleInstance): if another instance
    already holds it (or a MyNotch process exists), the installed MyNotch.exe is launched once
    with --show so the running instance brings its window forward, and the wrapper exits 0.

    Every run writes a timestamped trace to
        %LOCALAPPDATA%\MyNotch\logs\startup.log
    (script start, delay, exe path, process/mutex check, launch result, exit code)
    so a failed boot is immediately diagnosable.

.PARAMETER DelaySeconds
    Seconds to wait before launching. Default 20. Ignored when -NoDelay is set.

.PARAMETER ExePath
    MyNotch.exe to launch. Defaults to %LOCALAPPDATA%\MyNotch\app\MyNotch.exe.

.PARAMETER NoDelay
    Start immediately (same as -DelaySeconds 0). For instant testing.
#>
[CmdletBinding()]
param(
    [int]$DelaySeconds = 20,
    [string]$ExePath = '',
    [switch]$NoDelay
)
$ErrorActionPreference = 'SilentlyContinue'

if ($NoDelay) { $DelaySeconds = 0 }

$installDir = Join-Path $env:LOCALAPPDATA 'MyNotch\app'
if ([string]::IsNullOrWhiteSpace($ExePath)) {
    $ExePath = Join-Path $installDir 'MyNotch.exe'
}

$logDir = Join-Path $env:LOCALAPPDATA 'MyNotch\logs'
$logPath = Join-Path $logDir 'startup.log'

function Write-StartupLog {
    param([string]$Message)
    $line = '{0}  {1}' -f (Get-Date).ToString('yyyy-MM-dd HH:mm:ss.fff'), $Message
    try {
        if (-not (Test-Path -LiteralPath $logDir)) {
            New-Item -ItemType Directory -Path $logDir -Force | Out-Null
        }
        Add-Content -LiteralPath $logPath -Value $line -Encoding UTF8
    } catch { }
}

# Keep the log bounded (~200 KB) so it never grows without limit.
try {
    if ((Test-Path -LiteralPath $logPath) -and ((Get-Item -LiteralPath $logPath).Length -gt 200KB)) {
        $keep = @(Get-Content -LiteralPath $logPath -Tail 400 -ErrorAction SilentlyContinue)
        Set-Content -LiteralPath $logPath -Value $keep -Encoding UTF8
    }
} catch { }

Write-StartupLog "----- MyNotch startup wrapper invoked (pid $PID, user $env:USERNAME) -----"
Write-StartupLog "DelaySeconds=$DelaySeconds NoDelay=$($NoDelay.IsPresent) ExePath=`"$ExePath`""

# Default 20-second startup delay (Start-Sleep -Seconds 20); skipped with -NoDelay / -DelaySeconds 0.
if ($DelaySeconds -gt 0) {
    Write-StartupLog "Sleep start: waiting $DelaySeconds second(s) after logon"
    Start-Sleep -Seconds $DelaySeconds
    Write-StartupLog 'Sleep end: delay complete, checking instance'
} else {
    Write-StartupLog 'Sleep skipped (DelaySeconds=0)'
}

if (-not (Test-Path -LiteralPath $ExePath)) {
    Write-StartupLog "Launch skipped: $ExePath not found"
    Write-StartupLog 'Exit code: 2'
    exit 2
}

# Log the build/version stamp next to the exe so every logon trace shows which binary ran.
$versionPath = Join-Path (Split-Path -Parent $ExePath) 'version.json'
if (Test-Path -LiteralPath $versionPath) {
    try {
        $v = Get-Content -LiteralPath $versionPath -Raw | ConvertFrom-Json
        Write-StartupLog "Build stamp: version=$($v.version) builtUtc=$($v.builtUtc) exeSha256=$($v.exeSha256)"
    } catch {
        Write-StartupLog "Build stamp unreadable: $($_.Exception.Message)"
    }
} else {
    Write-StartupLog 'Build stamp: version.json missing next to exe'
}

# Respect the single-instance mutex: only start if nothing named MyNotch is running.
$existing = @(Get-Process -Name 'MyNotch' -ErrorAction SilentlyContinue)
if ($existing.Count -gt 0) {
    $pids = ($existing | ForEach-Object { $_.Id }) -join ','
    $runningPaths = ($existing | ForEach-Object { $_.Path } | Where-Object { $_ }) -join ';'
    Write-StartupLog "Process check: MyNotch already running (pid $pids, path=$runningPaths)"
    if ($runningPaths -and ($runningPaths -ne $ExePath)) {
        Write-StartupLog "WARNING: running MyNotch.exe is not the installed exe '$ExePath' (stale/duplicate binary); restart it from the installed path."
    }
    # Launch the installed exe once with --show: the second instance posts WM_SHOWMYNOTCH
    # and exits, so the running instance restores/shows its window (tray, hidden, off-screen).
    try {
        $signal = Start-Process -FilePath $ExePath -ArgumentList '--show' -WorkingDirectory (Split-Path -Parent $ExePath) -PassThru
        if ($null -ne $signal) {
            $exited = $signal.WaitForExit(5000)
            if (-not $exited) { try { $signal.Kill() } catch { } }
            Write-StartupLog "Show signal sent to running instance (pid $($signal.Id) exited=$exited)"
        }
    } catch {
        Write-StartupLog "Show signal FAILED: $($_.Exception.Message)"
    }
    Write-StartupLog 'Launch skipped: mutex already held by another instance'
    Write-StartupLog 'Exit code: 0'
    exit 0
}
Write-StartupLog 'Process check: no MyNotch.exe running'

# Also probe the named mutex used by App.xaml.cs so we never race a just-starting instance.
$mutexState = 'unknown'
$createdNew = $false
$mutex = $null
try {
    $mutex = New-Object System.Threading.Mutex($true, 'Local\MyNotch.SingleInstance', [ref]$createdNew)
    if ($createdNew) {
        $mutexState = 'free'
        try { $mutex.ReleaseMutex() } catch { }
    } else {
        $mutexState = 'held'
    }
} catch {
    $mutexState = "probe-failed ($($_.Exception.Message))"
} finally {
    if ($null -ne $mutex) { try { $mutex.Dispose() } catch { } }
}

Write-StartupLog "Mutex check (Local\MyNotch.SingleInstance): $mutexState"
if ($mutexState -ne 'free') {
    Write-StartupLog 'Launch skipped: mutex already held by another instance'
    Write-StartupLog 'Exit code: 0'
    exit 0
}

try {
    $proc = Start-Process -FilePath $ExePath -WorkingDirectory (Split-Path -Parent $ExePath) -PassThru
    if ($null -ne $proc) {
        # Give the process a moment so an immediate crash (missing runtime, bad config) is logged.
        $exitedEarly = $proc.WaitForExit(3000)
        if ($exitedEarly) {
            Write-StartupLog "Launch FAILED: MyNotch.exe exited immediately (pid $($proc.Id), exit code $($proc.ExitCode))"
            Write-StartupLog "Exit code: $($proc.ExitCode)"
            exit 1
        }
        $actualPath = ''
        try { $actualPath = (Get-Process -Id $proc.Id -ErrorAction SilentlyContinue).Path } catch { }
        Write-StartupLog "Launch OK: started MyNotch.exe (pid $($proc.Id), path=`"$actualPath`", expected=`"$ExePath`")"
        if ($actualPath -and ($actualPath -ne $ExePath)) {
            Write-StartupLog "WARNING: launched path '$actualPath' differs from installed '$ExePath'."
        }
    } else {
        Write-StartupLog 'Launch FAILED: Start-Process returned no process handle'
        Write-StartupLog 'Exit code: 1'
        exit 1
    }
} catch {
    Write-StartupLog "Launch FAILED: $($_.Exception.Message)"
    Write-StartupLog 'Exit code: 1'
    exit 1
}
Write-StartupLog 'Exit code: 0'
exit 0
