$ErrorActionPreference = 'Continue'
Add-Type -AssemblyName System.Drawing, System.Windows.Forms
Add-Type @"
using System; using System.Runtime.InteropServices;
public static class U {
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f, int x, int y, uint d, IntPtr e);
}
"@
if (-not $out) { $out = "shots" }; New-Item -ItemType Directory -Force $out | Out-Null
$b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
"screen $($b.Width)x$($b.Height)" | Tee-Object "$out/info.txt"
function Shot($name) {
  "$((Get-Date).ToString('HH:mm:ss.fff')) shot $name start" | Add-Content "$out/times.txt"
  Start-Sleep -Milliseconds 900
  $bmp = New-Object System.Drawing.Bitmap $b.Width, $b.Height
  $g = [System.Drawing.Graphics]::FromImage($bmp); $g.CopyFromScreen(0, 0, 0, 0, $bmp.Size)
  $bmp.Save("$out/$name.png"); $g.Dispose(); $bmp.Dispose()
}
function Drag($x1, $y1, $x2, $y2, $ms, $hold = 0) {
  [U]::SetCursorPos($x1, $y1); Start-Sleep -Milliseconds 80
  [U]::mouse_event(2, 0, 0, 0, [IntPtr]::Zero)
  $n = 12; for ($i = 1; $i -le $n; $i++) {
    [U]::SetCursorPos([int]($x1 + ($x2 - $x1) * $i / $n), [int]($y1 + ($y2 - $y1) * $i / $n)); Start-Sleep -Milliseconds ([int]($ms / $n)) }
  if ($hold -gt 0) { Start-Sleep -Milliseconds $hold }
  [U]::mouse_event(4, 0, 0, 0, [IntPtr]::Zero)
}
function Tap($x, $y) { [U]::SetCursorPos($x, $y); [U]::mouse_event(2,0,0,0,[IntPtr]::Zero); Start-Sleep -Milliseconds 60; [U]::mouse_event(4,0,0,0,[IntPtr]::Zero) }

function RClick($x, $y) { [U]::SetCursorPos($x, $y); [U]::mouse_event(8,0,0,0,[IntPtr]::Zero); Start-Sleep -Milliseconds 60; [U]::mouse_event(16,0,0,0,[IntPtr]::Zero) }
function MoveTo($x, $y) { [U]::SetCursorPos($x, $y) }
function Esc { [System.Windows.Forms.SendKeys]::SendWait("{ESC}") }
$dir = "$env:APPDATA\Macify"; New-Item -ItemType Directory -Force $dir | Out-Null
$cx = [int]($b.Width / 2); $h = $b.Height; $w = $b.Width
