# MyNotch Deployment

MyNotch installs to `%LOCALAPPDATA%\MyNotch\app`. User data stays in `%APPDATA%\MyNotch`
(clipboard history, alarms, settings, reminders, notes, caches) and is never touched by the scripts.

## 1. First publish (local build)

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\publish-mynotch.ps1
```

Gracefully closes any running `MyNotch.exe`, runs
`dotnet publish -c Release -r win-x64 --self-contained false -o "%LOCALAPPDATA%\MyNotch\app"`,
writes a local `version.json`, and starts the published exe (single-instance mutex respected).
Add `-NoStart` to skip launching.

## 2. Register auto-start at logon

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\register-startup.ps1
```

Creates the Task Scheduler task **MyNotch AutoStart** ("At log on", current user) that runs
`%LOCALAPPDATA%\MyNotch\app\start-mynotch.ps1` hidden (copied from `scripts\` so the logon
task never depends on the repository). The wrapper waits 10 minutes (`Start-Sleep -Seconds 600`)
before starting MyNotch; if an instance is already running it launches the installed exe with
`--show`, which signals the running instance to restore its window (tray, hidden, minimized or
off-screen) and exits. It also creates a Start Menu shortcut.

Pass `-IncludeStartupShortcut` to also create/update `shell:startup\MyNotch.lnk` (runs the
wrapper with `-NoDelay` for an instant start at logon). For instant testing without waiting:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File "%LOCALAPPDATA%\MyNotch\app\start-mynotch.ps1" -NoDelay
```

Every wrapper/registration run logs to `%LOCALAPPDATA%\MyNotch\logs\startup.log` (timestamp,
delay, exe path, process/mutex check, launch result, exit code).

Disable later:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\unregister-startup.ps1
```

## 3. Update from the latest GitHub Release

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\update-mynotch.ps1
```

Reads `%LOCALAPPDATA%\MyNotch\app\version.json`, checks the repository's `latest` GitHub Release,
compares the tag/version, downloads `MyNotch-win-x64.zip`, verifies its SHA256, stops
`MyNotch.exe`, swaps the app files (never touching `%APPDATA%\MyNotch`), and relaunches.
Use `-Repo "owner/repo"` for a different repository, `-CheckOnly` to just report, `-Force` to
reinstall, `-NoStart` to skip relaunching.

The updater is external to `MyNotch.exe`; the WPF app never runs network update logic.

## GitHub Actions

Pushing to `main` runs `.github/workflows/release.yml`: restore, Release build with
`-warnaserror`, publish win-x64, zip to `MyNotch-win-x64.zip`, write `MyNotch-win-x64.zip.sha256`
and `version.json`, upload artifacts, and publish:
- a per-build GitHub Release tagged `build-<run number>`, and
- a rolling `latest` release (updated on every push) that `update-mynotch.ps1` reads by default.

## Requirements

- .NET SDK 10 or newer (framework-dependent publish; .NET 10 Desktop Runtime needed at runtime).
- Git only if you build locally.
