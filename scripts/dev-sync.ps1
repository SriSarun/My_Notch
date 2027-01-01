<#
.SYNOPSIS
    Dev-sync helper: after every local build, copies the fresh build output into the installed
    folder %LOCALAPPDATA%\MyNotch\app, closes any running MyNotch (including a stale bin\Debug
    instance launched by `dotnet run` / VS Code) and relaunches the freshly synced installed exe.

.DESCRIPTION
    Called automatically after every `dotnet build` by the MyNotch.csproj post-build target
    (skippable with `-p:SkipDevSync=true` or `-p:Relaunch=false`). Can also be run by hand.

    - Source:  $(Repo)\bin\<Configuration>\net10.0-windows10.0.19041.0\ (or -BuildDir)
    - Target:  %LOCALAPPDATA%\MyNotch\app   (the only exe the "MyNotch AutoStart" task launches)
    - Never touches %APPDATA%\MyNotch (user JSON data).
    - Writes version.json (timestamp + git commit + exe sha256) to the target.
    - Stops every MyNotch.exe process, syncs, then relaunches the installed exe so the app you
      see is always the installed, up-to-date binary (never a stale dev copy).

.PARAMETER BuildDir
    Folder containing the built MyNotch.exe. Defaults to the configuration's output directory.

.PARAMETER Configuration
    Build configuration name (Debug / Release). Defaults to Debug.

.PARAMETER RepoRoot
    Repository root. Defaults to the parent folder of this script.

.PARAMETER NoRelaunch
    Do not start the installed exe after syncing.

.PARAMETER Quiet
    Suppress console noise (used by the MSBuild target).
#>
[CmdletBinding()]
param(
    [string]$BuildDir = '',
    [string]$Configuration = 'Debug',
    [string]$RepoRoot = '',
    [switch]$NoRelaunch,
    [switch]$Quiet
)

$ErrorActionPreference = 'SilentlyContinue'

function Say([string]$m) { if (-not $Quiet) { Write-Host $m } }

if ([string]::IsNullOrWhiteSpace($RepoRoot)) {
    $RepoRoot = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
}
if ([string]::IsNullOrWhiteSpace($BuildDir)) {
    $BuildDir = Join-Path $RepoRoot "bin\$Configuration\net10.0-windows10.0.19041.0"
}
# A trailing backslash before a closing quote is consumed as an escape by the PowerShell CLI
# (-File argument parsing), so normalize it away.
$BuildDir = $BuildDir.TrimEnd('\', '/')

$installDir = Join-Path $env:LOCALAPPDATA 'MyNotch\app'
$exePath    = Join-Path $installDir 'MyNotch.exe'
$sourceExe  = Join-Path $BuildDir 'MyNotch.exe'

if (-not (Test-Path -LiteralPath $sourceExe)) {
    Say "dev-sync: '$sourceExe' not found - nothing to sync."
    exit 0
}

if (-not (Test-Path -LiteralPath $installDir)) {
    New-Item -ItemType Directory -Path $installDir -Force | Out-Null
}

function Stop-AllMyNotch {
    $procs = @(Get-Process -Name 'MyNotch' -ErrorAction SilentlyContinue)
    if ($procs.Count -eq 0) { return }
    # Ask visible windows to close first (lets the app save state), then force the rest.
    foreach ($p in $procs) {
        try { if ($p.MainWindowHandle -ne [IntPtr]::Zero) { [void]$p.CloseMainWindow() } } catch { }
    }
    $deadline = (Get-Date).AddSeconds(4)
    while ((Get-Date) -lt $deadline -and @(Get-Process -Name 'MyNotch' -ErrorAction SilentlyContinue).Count -gt 0) {
        Start-Sleep -Milliseconds 200
    }
    foreach ($p in @(Get-Process -Name 'MyNotch' -ErrorAction SilentlyContinue)) {
        try { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } catch { }
    }
    if ($procs.Count -gt 0) { Start-Sleep -Milliseconds 400 }
}

# 1) Always stop every MyNotch instance so no stale dev/debug copy stays on screen, then
#    copy the fresh build into the install dir.
Stop-AllMyNotch

$patterns = @('MyNotch.exe', 'MyNotch.dll', 'MyNotch.pdb', 'MyNotch.deps.json', 'MyNotch.runtimeconfig.json')
foreach ($f in @(Get-ChildItem -LiteralPath $BuildDir -Filter 'Microsoft.Web.WebView2.*.dll' -ErrorAction SilentlyContinue)) {
    $patterns += $f.Name
}
foreach ($f in @(Get-ChildItem -LiteralPath $BuildDir -Filter '*WIN-RE748GB57IT*' -ErrorAction SilentlyContinue)) {
    $patterns += $f.Name
}
foreach ($name in $patterns) {
    $src = Join-Path $BuildDir $name
    $dst = Join-Path $installDir $name
    if ((Test-Path -LiteralPath $src)) {
        $h1 = (Get-FileHash -LiteralPath $src -Algorithm SHA256).Hash
        $h2 = if (Test-Path -LiteralPath $dst) { (Get-FileHash -LiteralPath $dst -Algorithm SHA256).Hash } else { '' }
        if ($h1 -ne $h2) {
            try { Copy-Item -LiteralPath $src -Destination $dst -Force -ErrorAction Stop } catch { }
        }
    }
}

# Copy native runtime dependencies (e.g. WebView2Loader.dll) so AI Hub loads instantly.
$runtimesSrc = Join-Path $BuildDir 'runtimes'
$runtimesDst = Join-Path $installDir 'runtimes'
if (Test-Path -LiteralPath $runtimesSrc) {
    try { Copy-Item -LiteralPath $runtimesSrc -Destination $runtimesDst -Recurse -Force -ErrorAction Stop } catch { }
}

# 2) Stamp version.json (timestamp + git commit + exe sha256), used by StartupDiagnostics.
$commit = ''
try { $commit = (& git -C $RepoRoot rev-parse --short HEAD 2>$null | Out-String).Trim() } catch { }
$stamp = (Get-Date).ToUniversalTime().ToString('yyyyMMdd-HHmmss')
$version = if ($commit) { "dev-$commit-$stamp" } else { "dev-$stamp" }
$sha = if (Test-Path -LiteralPath $exePath) { (Get-FileHash -LiteralPath $exePath -Algorithm SHA256).Hash.ToLowerInvariant() } else { '' }
$doc = [ordered]@{
    version   = $version
    commit    = $commit
    source    = 'dev-sync'
    builtUtc  = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
    exePath   = $exePath
    exeSha256 = $sha
}
$doc | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $installDir 'version.json') -Encoding UTF8
Say "dev-sync: synced '$sourceExe' -> '$exePath' (version=$version)."

# 3) Relaunch the installed exe so the visible app is the freshly synced installed binary.
if (-not $NoRelaunch -and (Test-Path -LiteralPath $exePath)) {
    Start-Process -FilePath $exePath -WorkingDirectory $installDir | Out-Null
    Say 'dev-sync: relaunched installed MyNotch.exe.'
}
exit 0