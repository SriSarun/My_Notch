# MyNotch Deployment

MyNotch installs to `%LOCALAPPDATA%\MyNotch\app`. User data stays in `%APPDATA%\MyNotch`
(clipboard history, alarms, settings, cached exchange rates) and is never touched by the scripts.

## 1. First publish

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\publish-mynotch.ps1
```

Gracefully closes any running `MyNotch.exe`, runs
`dotnet publish -c Release -r win-x64 --self-contained false -o "%LOCALAPPDATA%\MyNotch\app"`,
and starts the published exe (single-instance mutex respected). Add `-NoStart` to skip launching.

## 2. Register auto-start at logon

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\register-startup.ps1
```

Creates the Task Scheduler task **MyNotch AutoStart** ("At log on", current user) that runs
`scripts\start-mynotch.ps1` hidden. The wrapper waits 10 minutes (`Start-Sleep -Seconds 600`)
before starting MyNotch and only starts it if no instance is already running.

Disable later:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\unregister-startup.ps1
```

## 3. Sync / update from Git

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\update-mynotch.ps1
```

Fetches `origin`, pulls `main` if there is a newer commit, republishes to `%LOCALAPPDATA%\MyNotch\app`
(gracefully closing and relaunching MyNotch), without touching `%APPDATA%\MyNotch`.
Use `-Force` to republish even when already up to date.

The updater is external to `MyNotch.exe`; the WPF app never runs `git` or `dotnet`.

## GitHub Actions

Pushing to `main` runs `.github/workflows/release.yml`: restore, Release build with
`-warnaserror`, publish win-x64, upload `MyNotch-win-x64.zip` as an artifact, and create a
GitHub Release tagged `build-<run number>`.

## Requirements

- .NET SDK 10 or newer (framework-dependent publish; .NET 10 Desktop Runtime needed at runtime).
- Git for `update-mynotch.ps1`.
