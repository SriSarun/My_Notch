$path = Join-Path (Split-Path $PSScriptRoot -Parent) 'DinoGame.cs'
$lines = [System.IO.File]::ReadAllLines($path)
$startIdx = -1; $endIdx = -1
for ($i = 0; $i -lt $lines.Length; $i++) {
  if ($startIdx -lt 0 -and $lines[$i] -match '// ---------- Human runner \(articulated') { $startIdx = $i; break }
}
for ($i = $lines.Length - 1; $i -ge 0; $i--) {
  if ($lines[$i] -match '^\s{4}void DrawDinoOverlayShade\(') { $endIdx = $i; break }
}
if ($startIdx -lt 0 -or $endIdx -lt 0 -or $endIdx -le $startIdx) { Write-Output "FAILED bounds start=$startIdx end=$endIdx"; exit 1 }
$block = [System.IO.File]::ReadAllText((Join-Path $PSScriptRoot '..\.dino_runner_block.txt')).TrimEnd("`r","`n")
$before = $lines[0..($startIdx - 1)]
$after = $lines[$endIdx..($lines.Length - 1)]
$out = @()
$out += $before
$out += ($block -split "`r?`n")
$out += $after
[System.IO.File]::WriteAllLines($path, $out, (New-Object System.Text.UTF8Encoding($false)))
Write-Output "Spliced: old lines $($lines.Length), new lines $($out.Length) (block at $startIdx, DrawDinoOverlayShade moved to $($before.Length + ($block -split "`r?`n").Length))"