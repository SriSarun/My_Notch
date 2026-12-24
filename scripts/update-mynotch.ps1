<#
.SYNOPSIS
    Syncs the local repository to the latest origin/main, republishes MyNotch to
    %LOCALAPPDATA%\MyNotch\app, and relaunches it.

.DESCRIPTION
    External updater (never run git/dotnet from inside the WPF app).
    - Fetches origin. If origin/main has a newer commit (or -Force), fast-forwards/pulls.
    - Rebuilds and republishes via publish-mynotch.ps1 (which gracefully closes MyNotch,
      replaces app files, and relaunches respecting the single-instance mutex).
    - Never touches %APPDATA%\MyNotch (clipboard history, alarms, settings, cached rates).

.PARAMETER Force
    Rebuild/redeploy even if local main is already up to date.

.PARAMETER Branch
    Branch to track. Defaults to main.

.PARAMETER RepoRoot
    Repository root. Defaults to the parent folder of this script.
#>
[CmdletBinding()]
param(
    [switch]$Force,
    [string]$Branch = 'main',
    [string]$RepoRoot = ''
)

$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($RepoRoot)) {
    $RepoRoot = Split-Path -Parent $PSScriptRoot
}

if (-not (Test-Path -LiteralPath (Join-Path $RepoRoot '.git'))) {
    throw "'$RepoRoot' is not a git repository."
}

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$publishScript = Join-Path $scriptDir 'publish-mynotch.ps1'
if (-not (Test-Path -LiteralPath $publishScript)) {
    throw "Publish script not found: '$publishScript'"
}

Push-Location $RepoRoot
try {
    $dirty = & git status --porcelain
    if ($LASTEXITCODE -ne 0) { throw 'git status failed.' }
    if ($dirty) {
        Write-Warning 'Working tree has uncommitted changes; continuing, but pull may fail.'
    }

    Write-Host 'Fetching origin...'
    & git fetch origin $Branch
    if ($LASTEXITCODE -ne 0) { throw "git fetch origin $Branch failed." }

    $localHead  = (& git rev-parse HEAD).Trim()
    $remoteHead = (& git rev-parse "origin/$Branch").Trim()

    if ($localHead -eq $remoteHead -and -not $Force) {
        Write-Host "Already up to date on $Branch ($($localHead.Substring(0,7))). Use -Force to republish anyway."
        return
    }

    if ($localHead -ne $remoteHead) {
        Write-Host "Newer commit on origin/$Branch ($($remoteHead.Substring(0,7))). Pulling..."
        & git pull --ff-only origin $Branch
        if ($LASTEXITCODE -ne 0) { throw "git pull --ff-only origin $Branch failed (local changes or divergent history)." }
    }
    else {
        Write-Host "-Force set: republishing current commit $($localHead.Substring(0,7))."
    }
}
finally {
    Pop-Location
}

& $publishScript -RepoRoot $RepoRoot
if ($LASTEXITCODE -ne 0) {
    throw "Publish failed with exit code $LASTEXITCODE."
}

Write-Host 'MyNotch update complete.'
