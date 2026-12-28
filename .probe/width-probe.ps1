Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class W2 {
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
    public delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc p, IntPtr l);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr h, out RECT r);
    public static string TopWindows(uint pid) {
        var sb = new System.Text.StringBuilder();
        EnumWindows((h, l) => {
            uint p; GetWindowThreadProcessId(h, out p);
            if (p == pid) {
                RECT r; GetWindowRect(h, out r);
                RECT c; GetClientRect(h, out c);
                int w = r.R - r.L, hh = r.B - r.T;
                if (w > 100 && hh > 20 && hh < 60) sb.AppendFormat("[{0} win {1}x{2} client {3}x{4} @({5},{6})] ", h, w, hh, c.R, c.B, r.L, r.T);
            }
            return true;
        }, IntPtr.Zero);
        return sb.ToString();
    }
}
"@
$sw = [Diagnostics.Stopwatch]::StartNew()
$times = @(3, 8, 9.8, 10.1, 10.25, 10.35, 10.45, 10.55, 10.7, 11, 12, 13, 14, 14.7, 14.9, 15.05, 15.2, 15.4, 15.7, 16.6)
foreach ($t in $times) {
    while ($sw.Elapsed.TotalSeconds -lt $t) { Start-Sleep -Milliseconds 15 }
    $p = Get-Process -Name MyNotch -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $p) { "t=$t no process"; continue }
    "t=$($sw.Elapsed.TotalSeconds.ToString('F2')) " + [W2]::TopWindows([uint32]$p.Id)
}
