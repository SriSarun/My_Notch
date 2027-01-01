<#
.SYNOPSIS
    Checks the GitHub repository's latest release, verifies its SHA256, and updates
    %LOCALAPPDATA%\MyNotch\app in place.

.DESCRIPTION
    External updater (never run network/update logic from inside the WPF app).
    - Reads %LOCALAPPDATA%\MyNotch\app\version.json (written by the release pipeline).
    - Queries the GitHub Releases API for the latest release tag + SHA256.
    - If newer, downloads MyNotch-win-x64.zip, verifies its SHA256, gracefully stops
      MyNotch.exe, swaps the app files, writes the new version.json and relaunches.
    - Never touches %APPDATA%\MyNotch (settings, clipboard, alarms, notes, caches).

    Works on any PC out of the box with just:
        powershell -NoProfile -ExecutionPolicy Bypass -File update-mynotch.ps1

.PARAMETER Repo
    GitHub repository in "owner/repo" form. Defaults to SriSarun/My_Notch.

.PARAMETER ReleaseTag
    Release tag to check (default: "latest", the rolling release from main).

.PARAMETER Force
    Reinstall even when the installed version already matches.

.PARAMETER NoStart
    Do not relaunch MyNotch after updating.

.PARAMETER CheckOnly
    Report whether an update is available without downloading.

.PARAMETER InstallDir
    Install directory. Defaults to %LOCALAPPDATA%\MyNotch\app.
#>
[CmdletBinding()]
param(
    [string]$Repo = 'SriSarun/My_Notch',
    [string]$ReleaseTag = 'latest',
    [switch]$Force,
    [switch]$NoStart,
    [switch]$CheckOnly,
    [string]$InstallDir = ''
)

$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

if ([string]::IsNullOrWhiteSpace($InstallDir)) {
    $InstallDir = Join-Path $env:LOCALAPPDATA 'MyNotch\app'
}
$versionPath = Join-Path $InstallDir 'version.json'
$exePath     = Join-Path $InstallDir 'MyNotch.exe'
$assetName   = 'MyNotch-win-x64.zip'
$logDir      = Join-Path $env:LOCALAPPDATA 'MyNotch\logs'
$logPath     = Join-Path $logDir 'startup.log'
$taskName    = 'MyNotch AutoStart'

if ($Repo -notmatch '^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$') {
    throw "Invalid -Repo '$Repo'. Expected 'owner/repo'."
}

function Write-UpdateLog {
    param([string]$Message)
    $line = '{0}  [update] {1}' -f (Get-Date).ToString('yyyy-MM-dd HH:mm:ss.fff'), $Message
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
    if ($procs.Count -eq 0) { return }

    Write-Host "Closing $($procs.Count) running MyNotch instance(s)..."
    $closeRequested = $false
    foreach ($p in $procs) {
        try {
            if ($p.MainWindowHandle -ne [IntPtr]::Zero) {
                [void]$p.CloseMainWindow()
                $closeRequested = $true
            }
        } catch { }
    }

    if ($closeRequested) {
        $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
        while ((Get-Date) -lt $deadline) {
            if (@(Get-Process -Name 'MyNotch' -ErrorAction SilentlyContinue).Count -eq 0) { return }
            Start-Sleep -Milliseconds 250
        }
    }

    foreach ($p in @(Get-Process -Name 'MyNotch' -ErrorAction SilentlyContinue)) {
        try { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } catch { }
    }
    Start-Sleep -Milliseconds 500
}

function Sync-StartupRegistration {
    param([string]$RepoDir)
    try {
        $regScript = Join-Path $InstallDir 'register-startup.ps1'
        if (-not (Test-Path -LiteralPath $regScript)) {
            $regScript = Join-Path $RepoDir 'scripts\register-startup.ps1'
        }
        if (-not (Test-Path -LiteralPath $regScript)) {
            Write-Warning 'register-startup.ps1 not found; skipping startup verification.'
            return
        }

        $needsRegister = $false
        $task = Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
        if ($null -eq $task) {
            Write-UpdateLog "Task Scheduler task '$taskName' is not registered; registering it."
            $needsRegister = $true
        } else {
            $actions = @($task.Actions | ForEach-Object { "$($_.Execute) $($_.Arguments)" }) -join ' | '
            if ($actions -notlike "*$InstallDir*" -or $actions -notlike '*start-mynotch.ps1*') {
                Write-UpdateLog "Task '$taskName' does not point at '$InstallDir\start-mynotch.ps1' ($actions); re-registering."
                $needsRegister = $true
            } else {
                Write-UpdateLog "Task '$taskName' verified: points at '$InstallDir\start-mynotch.ps1'."
            }
        }

        $shell = New-Object -ComObject WScript.Shell
        $startMenuShortcut = Join-Path ([Environment]::GetFolderPath('Programs')) 'MyNotch.lnk'
        if (-not (Test-Path -LiteralPath $startMenuShortcut)) {
            $needsRegister = $true
        } else {
            $sc = $shell.CreateShortcut($startMenuShortcut)
            if ($sc.TargetPath -ne $exePath) {
                Write-UpdateLog "Start Menu shortcut points at '$($sc.TargetPath)' instead of '$exePath'; re-registering."
                $needsRegister = $true
            }
        }

        $startupShortcut = Join-Path ([Environment]::GetFolderPath('Startup')) 'MyNotch.lnk'
        if (Test-Path -LiteralPath $startupShortcut) {
            $sc = $shell.CreateShortcut($startupShortcut)
            if ($sc.Arguments -notlike "*$InstallDir*" -or $sc.TargetPath -like '*MyNotch.exe') {
                Write-UpdateLog "Startup shortcut points elsewhere ('$($sc.TargetPath) $($sc.Arguments)'); re-registering."
                $needsRegister = $true
            }
        }

        if ($needsRegister) {
            $ps = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
            $regArgs = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $regScript)
            if (Test-Path -LiteralPath $startupShortcut) { $regArgs += '-IncludeStartupShortcut' }
            & $ps @regArgs
            if ($LASTEXITCODE -ne 0) { Write-Warning "register-startup.ps1 exited with code $LASTEXITCODE." }
        }

        # Flag duplicate MyNotch.exe copies / shortcuts that could launch an old binary at reboot.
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
        foreach ($root in $searchRoots) {
            foreach ($f in @(Get-ChildItem -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue)) {
                if ($f.PSIsContainer) { continue }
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
                Write-UpdateLog "DUPLICATE flagged: '$dup' (not the installed '$exePath')"
                if ($dup -like '*.lnk') {
                    try {
                        Remove-Item -LiteralPath $dup -Force -ErrorAction Stop
                        Write-UpdateLog "Removed duplicate shortcut: '$dup'"
                    } catch {
                        Write-UpdateLog "Could not remove duplicate shortcut '$dup': $($_.Exception.Message)"
                    }
                }
            }
        } else {
            Write-UpdateLog 'No duplicate MyNotch.exe shortcuts/copies found in Desktop/Start Menu/Startup/Downloads.'
        }

        $verifyTask = Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
        if ($null -ne $verifyTask) {
            $verifyAction = @($verifyTask.Actions | ForEach-Object { "$($_.Execute) $($_.Arguments)" }) -join ' | '
            Write-UpdateLog "Task verification: $verifyAction"
        }
    } catch {
        Write-Warning "Startup verification failed: $($_.Exception.Message)"
    }
}

function Get-Json($uri) {
    $headers = @{
        'User-Agent' = 'MyNotch-Updater'
        'Accept'     = 'application/vnd.github+json'
    }
    if ($env:GITHUB_TOKEN) { $headers['Authorization'] = "Bearer $($env:GITHUB_TOKEN)" }
    Invoke-RestMethod -Uri $uri -Headers $headers -TimeoutSec $script:NetTimeoutSec
}

# Offline safety: probe DNS/TCP quickly before touching the API. When the machine is offline
# (no DNS, no route, all packets dropped) this returns false immediately instead of letting
# Invoke-RestMethod hang for its full 30 s timeout. Never blocks startup or throws.
function Test-Online {
    param([string]$HostName = 'api.github.com', [int]$TimeoutMs = 2500)
    try {
        # Cheap OS-level network check first: if the machine reports no network, don't even
        # attempt DNS (which can take 10+ s on a disconnected adapter).
        try {
            if ([System.Net.NetworkInformation.NetworkInterface]::GetIsNetworkAvailable() -eq $false) { return $false }
        } catch { }
        # Resolve asynchronously with a hard wait so a broken/slow DNS server can never hang
        # startup or the updater for minutes.
        $dnsTask = [System.Net.Dns]::GetHostAddressesAsync($HostName)
        if (-not $dnsTask.Wait($TimeoutMs)) { return $false }
        $ips = @($dnsTask.Result)
        if ($ips.Count -eq 0) { return $false }
        $client = New-Object System.Net.Sockets.TcpClient
        try {
            $iar = $client.BeginConnect($ips[0], 443, $null, $null)
            if (-not $iar.AsyncWaitHandle.WaitOne($TimeoutMs, $false)) { return $false }
            $client.EndConnect($iar)
            return $true
        } finally { $client.Close() }
    } catch { return $false }
}

function Write-OfflineAndExit {
    param([string]$Detail, [int]$ExitCode = 0)
    $msg = "Offline or unreachable ($Detail). Skipping update check - MyNotch keeps running with its local build."
    Write-UpdateLog $msg
    Write-Host $msg
    exit $ExitCode
}

$script:NetTimeoutSec = 20

Write-Host "Checking GitHub release '$ReleaseTag' in $Repo ..."
if (-not (Test-Online -HostName 'api.github.com')) {
    # Gateway offline (airplane mode, no Wi-Fi, firewall blocking github) - exit quietly so
    # logon/startup/relaunch flows are never blocked or fail with a stack trace.
    Write-OfflineAndExit 'no connectivity to api.github.com' 0
}

try {
    $release = Get-Json "https://api.github.com/repos/$Repo/releases/tags/$ReleaseTag"
} catch {
    $msg = $_.Exception.Message
    if ($msg -match '404|Not Found') {
        throw "No '$ReleaseTag' release found in $Repo yet. Push to main so the release workflow publishes it, or pass -ReleaseTag <tag> / -Repo owner/repo."
    }
    # Any network/transport failure at this point is treated as offline. The local install
    # (and blocked-at-the-edges user data in %APPDATA%\MyNotch) is left untouched.
    Write-OfflineAndExit $msg 0
}
$remoteTag = [string]$release.tag_name

# The pipeline writes version.json as a release asset; fall back to the release body/tag.
$assets = @($release.assets)
$versionAsset = $assets | Where-Object { $_.name -eq 'version.json' } | Select-Object -First 1
$zipAsset     = $assets | Where-Object { $_.name -eq $assetName } | Select-Object -First 1
$shaAsset     = $assets | Where-Object { $_.name -eq "$assetName.sha256" } | Select-Object -First 1

if ($null -eq $zipAsset) { throw "Release '$ReleaseTag' has no asset named '$assetName'." }

$remoteVersion = $remoteTag
$remoteSha = $null
if ($versionAsset) {
    try {
        $remoteVersion = [string](Invoke-RestMethod -Uri $versionAsset.browser_download_url -Headers @{ 'User-Agent' = 'MyNotch-Updater' } -TimeoutSec $script:NetTimeoutSec).version
    } catch {
        Write-OfflineAndExit $_.Exception.Message 0
    }
}
if ($shaAsset) {
    try {
        $shaText = (Invoke-WebRequest -Uri $shaAsset.browser_download_url -UseBasicParsing -TimeoutSec $script:NetTimeoutSec).Content
        if ($shaText -match '([0-9a-fA-F]{64})') { $remoteSha = $Matches[1].ToLowerInvariant() }
    } catch {
        Write-OfflineAndExit $_.Exception.Message 0
    }
}

# Fallback: GitHub's asset digest field (sha256:...) when the .sha256 asset is missing.
if (-not $remoteSha -and $zipAsset.digest -and ([string]$zipAsset.digest) -match 'sha256:([0-9a-fA-F]{64})') {
    $remoteSha = $Matches[1].ToLowerInvariant()
}

$localVersion = ''
if (Test-Path -LiteralPath $versionPath) {
    try { $localVersion = [string]((Get-Content -LiteralPath $versionPath -Raw | ConvertFrom-Json).version) } catch { }
}

Write-Host "Installed: $(if ($localVersion) { $localVersion } else { '(none)' })   Remote: $remoteVersion   Tag: $remoteTag"

if ($localVersion -and $localVersion -eq $remoteVersion -and -not $Force) {
    Write-Host 'MyNotch is already up to date. Use -Force to reinstall.'
    return
}

if ($CheckOnly) {
    Write-Host 'Update available.'
    return
}

$tempDir = Join-Path $env:TEMP ("MyNotchUpdate-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tempDir -Force | Out-Null
try {
    $zipPath = Join-Path $tempDir $assetName
    Write-Host "Downloading $($zipAsset.browser_download_url) ..."
    try {
        Invoke-WebRequest -Uri $zipAsset.browser_download_url -OutFile $zipPath -UseBasicParsing -TimeoutSec 180
    } catch {
        # Drop mid-download (airplane mode, hotspot gone) must leave the install untouched.
        Write-OfflineAndExit $_.Exception.Message 0
    }

    $actualSha = (Get-FileHash -Algorithm SHA256 -Path $zipPath).Hash.ToLowerInvariant()
    if ($remoteSha) {
        if ($actualSha -ne $remoteSha) {
            throw "SHA256 mismatch for $assetName. Expected $remoteSha, got $actualSha."
        }
        Write-Host "SHA256 verified: $actualSha"
    } else {
        Write-Warning "Release did not publish a SHA256 digest; downloaded hash is $actualSha."
    }

    $extractDir = Join-Path $tempDir 'extract'
    Expand-Archive -LiteralPath $zipPath -DestinationPath $extractDir -Force
    if (-not (Test-Path -LiteralPath (Join-Path $extractDir 'MyNotch.exe'))) {
        throw "The downloaded archive does not contain MyNotch.exe."
    }

    Stop-MyNotchGracefully

    if (-not (Test-Path -LiteralPath $InstallDir)) {
        New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null
    }

    # Keep the startup wrapper/registration scripts (and version.json until rewritten below) so the
    # scheduled task never ends up pointing at a missing script. Everything else is replaced.
    $keepNames = @('version.json', 'start-mynotch.ps1', 'register-startup.ps1', 'unregister-startup.ps1')
    $preserved = @{}
    foreach ($name in $keepNames) {
        $p = Join-Path $InstallDir $name
        if ($name -ne 'version.json' -and (Test-Path -LiteralPath $p)) {
            $preserved[$name] = Join-Path $tempDir $name
            Copy-Item -LiteralPath $p -Destination $preserved[$name] -Force
        }
    }

    # Swap app files only; %APPDATA%\MyNotch is never touched.
    Write-UpdateLog "Installing to '$InstallDir' ..."
    Get-ChildItem -LiteralPath $InstallDir -Force | ForEach-Object {
        if ($_.Name -eq 'version.json') { return }
        Remove-Item -LiteralPath $_.FullName -Recurse -Force -ErrorAction SilentlyContinue
    }
    Copy-Item -Path (Join-Path $extractDir '*') -Destination $InstallDir -Recurse -Force
    # Restore the wrapper scripts if the archive did not ship them.
    foreach ($name in $preserved.Keys) {
        $dest = Join-Path $InstallDir $name
        if (-not (Test-Path -LiteralPath $dest)) {
            Copy-Item -LiteralPath $preserved[$name] -Destination $dest -Force
        }
    }

    $exeSha = (Get-FileHash -Algorithm SHA256 -LiteralPath $exePath).Hash.ToLowerInvariant()
    $versionDoc = [ordered]@{
        version    = $remoteVersion
        tag        = $remoteTag
        repo       = $Repo
        asset      = $assetName
        sha256     = $actualSha
        builtUtc   = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
        updatedUtc = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
        exePath    = $exePath
        exeSha256  = $exeSha
    }
    $versionDoc | ConvertTo-Json | Set-Content -LiteralPath $versionPath -Encoding UTF8
    Write-UpdateLog "Build stamp: version=$remoteVersion updatedUtc=$($versionDoc.updatedUtc) exeSha256=$exeSha"
    Write-UpdateLog "Updated to $remoteVersion."

    Sync-StartupRegistration -RepoDir (Split-Path -Parent $MyInvocation.MyCommand.Path)

    if ($NoStart) {
        Write-Host 'Skipping relaunch (-NoStart).'
        return
    }
    if (@(Get-Process -Name 'MyNotch' -ErrorAction SilentlyContinue).Count -gt 0) {
        Write-Host 'MyNotch is already running; not launching another (single-instance mutex).'
        return
    }
    if (Test-Path -LiteralPath $exePath) {
        Write-Host 'Starting MyNotch...'
        Start-Process -FilePath $exePath -WorkingDirectory $InstallDir
    }
}
finally {
    Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
}
