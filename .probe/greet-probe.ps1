Add-Type -AssemblyName System.Windows.Forms, System.Drawing
$outDir = Join-Path $PSScriptRoot 'greet'
New-Item -ItemType Directory -Path $outDir -Force | Out-Null
$sw = [Diagnostics.Stopwatch]::StartNew()
$bounds = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
$cx = [int]($bounds.Width / 2)
$times = @(6, 9.7, 10.0, 10.12, 10.22, 10.32, 10.42, 10.55, 10.8, 11.2, 13.5, 14.7, 14.95, 15.1, 15.25, 15.45, 15.8, 16.5)
foreach ($t in $times) {
    while ($sw.Elapsed.TotalSeconds -lt $t) { Start-Sleep -Milliseconds 15 }
    $strip = New-Object System.Drawing.Bitmap 700, 46
    $g = [System.Drawing.Graphics]::FromImage($strip)
    $g.CopyFromScreen($cx - 350, 0, 0, 0, $strip.Size)
    $g.Dispose()
    $file = Join-Path $outDir ("t{0}.png" -f ($t.ToString('00.00', [Globalization.CultureInfo]::InvariantCulture)))
    $strip.Save($file, [System.Drawing.Imaging.ImageFormat]::Png)
    $strip.Dispose()
}
"done"
