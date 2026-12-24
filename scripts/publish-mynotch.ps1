<#
.SYNOPSIS
    Publishes MyNotch (Release, win-x64, framework-dependent) to %LOCALAPPDATA%\MyNotch\app
    and relaunches it.

.DESCRIPTION
    - Gracefully closes any running MyNotch.exe before replacing files.
    - Never touches %APPDATA%\MyNotch (clipboard history, alarms, settings, cached exchange rates).
    - Starts %LOCALAPPDATA%\MyNotch\app\MyNotch.exe after a successful publish, unless already running.

.PARAMETER NoStart
    Publish only; do not relaunch MyNotch.exe.

.PARAMETER RepoRoot
    Repository root. Defaults to the parent folder of this script.
#>
[CmdletBinding()]
param(
    [switch]$NoStart,
    [string]$RepoRoot = ''
)

$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($RepoRoot)) {
    $RepoRoot = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
}

$installDir = Join-Path $env:LOCALAPPDATA 'MyNotch\app'
$exePath    = Join-Path $installDir 'MyNotch.exe'
$project    = Join-Path $RepoRoot 'MyNotch.csproj'

if (-not (Test-Path -LiteralPath $project)) {
    throw "MyNotch.csproj not found at '$project'. Run this script from the repository."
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

Write-Host "Publishing MyNotch to '$installDir' ..."
Stop-MyNotchGracefully

if (-not (Test-Path -LiteralPath $installDir)) {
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

Write-Host "Publish succeeded: $exePath"

if ($NoStart) {
    Write-Host 'Skipping launch (-NoStart).'
    return
}

if (Test-MyNotchRunning) {
    Write-Host 'MyNotch is already running (single-instance mutex respected); not launching another.'
    return
}

Write-Host 'Starting MyNotch...'
Start-Process -FilePath $exePath -WorkingDirectory $installDir
Write-Host 'Done.'
