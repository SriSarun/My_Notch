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

if ($Repo -notmatch '^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$') {
    throw "Invalid -Repo '$Repo'. Expected 'owner/repo'."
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

function Get-Json($uri) {
    $headers = @{
        'User-Agent' = 'MyNotch-Updater'
        'Accept'     = 'application/vnd.github+json'
    }
    if ($env:GITHUB_TOKEN) { $headers['Authorization'] = "Bearer $($env:GITHUB_TOKEN)" }
    Invoke-RestMethod -Uri $uri -Headers $headers -TimeoutSec 30
}

Write-Host "Checking GitHub release '$ReleaseTag' in $Repo ..."
try {
    $release = Get-Json "https://api.github.com/repos/$Repo/releases/tags/$ReleaseTag"
} catch {
    $msg = $_.Exception.Message
    if ($msg -match '404|Not Found') {
        throw "No '$ReleaseTag' release found in $Repo yet. Push to main so the release workflow publishes it, or pass -ReleaseTag <tag> / -Repo owner/repo."
    }
    throw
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
    $remoteVersion = [string](Get-Json $versionAsset.browser_download_url).version
}
if ($shaAsset) {
    $shaText = (Invoke-WebRequest -Uri $shaAsset.browser_download_url -UseBasicParsing -TimeoutSec 30).Content
    if ($shaText -match '([0-9a-fA-F]{64})') { $remoteSha = $Matches[1].ToLowerInvariant() }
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
    Invoke-WebRequest -Uri $zipAsset.browser_download_url -OutFile $zipPath -UseBasicParsing -TimeoutSec 180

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

    # Swap app files only; %APPDATA%\MyNotch is never touched.
    Write-Host "Installing to '$InstallDir' ..."
    Get-ChildItem -LiteralPath $InstallDir -Force | ForEach-Object {
        if ($_.Name -eq 'version.json') { return }
        Remove-Item -LiteralPath $_.FullName -Recurse -Force -ErrorAction SilentlyContinue
    }
    Copy-Item -Path (Join-Path $extractDir '*') -Destination $InstallDir -Recurse -Force

    $versionDoc = [ordered]@{
        version  = $remoteVersion
        tag      = $remoteTag
        repo     = $Repo
        asset    = $assetName
        sha256   = $actualSha
        updatedUtc = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
    }
    $versionDoc | ConvertTo-Json | Set-Content -LiteralPath $versionPath -Encoding UTF8
    Write-Host "Updated to $remoteVersion."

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
