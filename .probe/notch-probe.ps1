Add-Type -AssemblyName System.Windows.Forms, System.Drawing
Add-Type @"
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
public static class Win32Probe {
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
    public delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc p, IntPtr l);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    public static List<IntPtr> Windows(uint pid) {
        var list = new List<IntPtr>();
        EnumWindows((h, l) => {
            uint p; GetWindowThreadProcessId(h, out p);
            if (p == pid) {
                RECT r; GetWindowRect(h, out r);
                if (r.R - r.L > 20 && r.B - r.T > 10) list.Add(h);
            }
            return true;
        }, IntPtr.Zero);
        return list;
    }
}
"@
$outDir = Join-Path $PSScriptRoot 'shots'
New-Item -ItemType Directory -Path $outDir -Force | Out-Null
$sw = [Diagnostics.Stopwatch]::StartNew()
$shots = @(4, 8.6, 9.8, 10.2, 10.8, 11.6, 12.6, 13.6, 14.5, 15.2, 15.9, 16.8)
foreach ($t in $shots) {
    while ($sw.Elapsed.TotalSeconds -lt $t) { Start-Sleep -Milliseconds 40 }
    $p = Get-Process -Name MyNotch -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $p) { "t=$t no process"; continue }
    $hs = [Win32Probe]::Windows([uint32]$p.Id)
    foreach ($h in $hs) {
        $rect = New-Object Win32Probe+RECT
        [void][Win32Probe]::GetWindowRect($h, [ref]$rect)
        $w = $rect.R - $rect.L; $hgt = $rect.B - $rect.T
        "t=$($sw.Elapsed.TotalSeconds.ToString('F2')) h=$h rect=($($rect.L),$($rect.T))-($($rect.R),$($rect.B))"
        $bmp = New-Object System.Drawing.Bitmap $w, $hgt
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $hdc = $g.GetHdc()
        [void][Win32Probe]::PrintWindow($h, $hdc, 2)
        $g.ReleaseHdc($hdc)
        $g.Dispose()
        $file = Join-Path $outDir ("t{0}.png" -f ($t.ToString('00.0', [Globalization.CultureInfo]::InvariantCulture)))
        $bmp.Save($file, [System.Drawing.Imaging.ImageFormat]::Png)
        $bmp.Dispose()
    }
}
