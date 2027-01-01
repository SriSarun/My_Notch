$ErrorActionPreference = 'SilentlyContinue'
# Stops every running MyNotch.exe (dev bin\Debug copy or the installed one) so the build can
# overwrite its output. Called by the MyNotchKillRunning MSBuild target before each build.
$procs = @(Get-Process -Name 'MyNotch' -ErrorAction SilentlyContinue)
foreach ($p in $procs) {
    try { if ($p.MainWindowHandle -ne [IntPtr]::Zero) { [void]$p.CloseMainWindow() } } catch { }
}
if ($procs.Count -gt 0) {
    $deadline = (Get-Date).AddSeconds(3)
    while ((Get-Date) -lt $deadline -and @(Get-Process -Name 'MyNotch' -ErrorAction SilentlyContinue).Count -gt 0) {
        Start-Sleep -Milliseconds 200
    }
    foreach ($p in @(Get-Process -Name 'MyNotch' -ErrorAction SilentlyContinue)) {
        try { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } catch { }
    }
    Start-Sleep -Milliseconds 300
}
exit 0