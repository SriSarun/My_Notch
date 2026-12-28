Add-Type @"
using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Collections.Generic;
public static class W4 {
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
    public delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc p, IntPtr l);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    public static string VisibleWindows(uint pid) {
        var sb = new StringBuilder();
        EnumWindows((h, l) => {
            uint p; GetWindowThreadProcessId(h, out p);
            if (p == pid && IsWindowVisible(h)) {
                RECT r; GetWindowRect(h, out r);
                var t = new StringBuilder(128); GetWindowText(h, t, 128);
                sb.AppendFormat("[{0} {1}x{2}@({3},{4}) title='{5}'] ", h, r.R - r.L, r.B - r.T, r.L, r.T, t);
            }
            return true;
        }, IntPtr.Zero);
        return sb.ToString();
    }
}
"@
$sw = [Diagnostics.Stopwatch]::StartNew()
$times = @(2, 8, 9.8, 10.0, 10.15, 10.25, 10.4, 10.6, 10.9, 11.5, 13, 15.0, 15.3, 15.6, 16.0, 16.8)
foreach ($t in $times) {
    while ($sw.Elapsed.TotalSeconds -lt $t) { Start-Sleep -Milliseconds 15 }
    $p = Get-Process -Name MyNotch -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $p) { "t=$t no process"; continue }
    "t=$($sw.Elapsed.TotalSeconds.ToString('F2')) " + [W4]::VisibleWindows([uint32]$p.Id)
}
