# MyNotch — Second-PC Setup (3 steps)

MyNotch now runs as a **normal Windows desktop app** (taskbar icon, minimize/maximize/resize/snap,
system tray menu, GitHub Release auto-updates) as well as the **Notch overlay**.

The app files live in `%LOCALAPPDATA%\MyNotch\app`; your personal data stays in
`%APPDATA%\MyNotch` (settings, clipboard, alarms, reminders, notes, weather cache).
An update **never** touches `%APPDATA%\MyNotch`.

Requirements: Windows 10/11 x64 and the **.NET 10 Desktop Runtime**.
(No Git, no .NET SDK needed on the second laptop.)

---

## Step 1 — Get the app (one copy/paste)

Open **Windows PowerShell** and run:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -Command "Invoke-WebRequest 'https://raw.githubusercontent.com/SriSarun/My_Notch/main/scripts/update-mynotch.ps1' -OutFile \"$env:TEMP\update-mynotch.ps1\"; & \"$env:TEMP\update-mynotch.ps1\" -Force"
```

If you forked the repository, pass your own repo:

```powershell
& "$env:TEMP\update-mynotch.ps1" -Force -Repo "yourname/yourrepo"
```

This downloads the latest `MyNotch-win-x64.zip` from the GitHub Release, verifies its SHA256,
installs to `%LOCALAPPDATA%\MyNotch\app` and starts MyNotch.

## Step 2 — Choose how it starts

- **Desktop app + Start Menu shortcut:** run once (from a `scripts` folder or the command below):

  ```powershell
  powershell -NoProfile -ExecutionPolicy Bypass -Command "Invoke-WebRequest 'https://raw.githubusercontent.com/SriSarun/My_Notch/main/scripts/register-startup.ps1' -OutFile \"$env:TEMP\register-startup.ps1\"; & \"$env:TEMP\register-startup.ps1\""
  ```

  This registers the **MyNotch AutoStart** Task Scheduler task (10-minute delay after logon,
  single-instance safe, logs to `%LOCALAPPDATA%\MyNotch\logs\startup.log`) and creates a
  **Start Menu → MyNotch** shortcut you can pin to the taskbar. Add `-IncludeStartupShortcut`
  to also create `shell:startup\MyNotch.lnk` for an instant start at logon.
  For instant testing run `powershell -NoProfile -ExecutionPolicy Bypass -File "%LOCALAPPDATA%\MyNotch\app\start-mynotch.ps1" -NoDelay`.

- Or simply open MyNotch from the Start Menu / taskbar. Use the tray icon (right-click) to
  switch between **Notch overlay mode** and **Desktop window mode**
  (also the header button next to the Snipping Tool icon, or Settings → Layout).

## Step 3 — Turn on auto-updates (one command anytime)

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File "$env:LOCALAPPDATA\MyNotch\update-mynotch.ps1"
```

To keep a script handy, copy `update-mynotch.ps1` to a folder you like
(e.g. `Documents\MyNotch\update-mynotch.ps1`) and run it whenever you want the newest release.
It checks the `latest` GitHub Release against `%LOCALAPPDATA%\MyNotch\app\version.json`, and only
downloads, verifies SHA256, stops MyNotch, swaps the app files and relaunches when something is newer.

Useful flags:

| Flag | Effect |
|---|---|
| `-CheckOnly` | Only report whether an update exists |
| `-Force` | Reinstall the latest release |
| `-NoStart` | Update but don't relaunch |
| `-Repo "owner/repo"` | Use another GitHub repository |
| `-ReleaseTag "build-12"` | Check a specific release tag instead of `latest` |

---

## Good to know

- **Modes:** *Notch overlay* (top-center floating notch, default) and *Desktop window*
  (taskbar visible, resize/snap/minimize/maximize, remembers size and position).
- **Tray menu:** Open, Clock, Weather, Focus & Time, Notch/Desktop mode, Settings, Exit.
- **Hotkeys:** `Alt+Space` launcher, `Alt+Shift+Space` restore notch. If another app owns
  `Alt+Shift+Space`, MyNotch falls back to `Ctrl+Alt+Shift+Space` then `Win+Shift+Space`.
- **Single instance:** launching MyNotch again (shortcut, `--show`, or the logon wrapper) just
  brings the running window forward — even if it was hidden, minimized or saved off-screen.
- **10-minute rule:** the logon auto-start waits 10 minutes (`Start-Sleep -Seconds 600`) before
  starting MyNotch; holiday alerts also respect a 10-minute startup delay and max 3/day persisted cap.
- **Manual update from a checkout:** `powershell -NoProfile -ExecutionPolicy Bypass -File scripts\publish-mynotch.ps1`
  builds locally; see `DEPLOY.md`.
