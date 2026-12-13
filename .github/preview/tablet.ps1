$ErrorActionPreference = 'Continue'
Add-Type -AssemblyName System.Drawing, System.Windows.Forms
Add-Type @"
using System; using System.Runtime.InteropServices;
public static class U {
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f, int x, int y, uint d, IntPtr e);
}
"@
$out = "shots"; New-Item -ItemType Directory -Force $out | Out-Null
$b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
"screen $($b.Width)x$($b.Height)" | Tee-Object "$out/info.txt"
function Shot($name) {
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

$dir = "$env:APPDATA\Macify"; New-Item -ItemType Directory -Force $dir | Out-Null
'{"TabletUI":"On","StartAtLogin":false}' | Set-Content "$dir\settings.json"
Shot "00-before"
Start-Process dist\Macify.exe -ArgumentList '--portable','--startup'
Start-Sleep 20; Shot "01-start"
$cx = [int]($b.Width / 2); $h = $b.Height
Start-Process notepad; Start-Sleep 4; Shot "02-app-open"
Drag $cx ($h - 10) $cx ($h - 300) 150; Start-Sleep 1; Shot "03-flick-home"
Drag ($cx + 300) ($h / 2) ($cx - 300) ($h / 2) 250; Shot "04-home-page-swipe"
Drag ($cx - 300) ($h / 2) ($cx + 300) ($h / 2) 250; Shot "05-home-page-back"
Start-Process notepad; Start-Sleep 4
Drag $cx ($h - 10) $cx ($h - 80) 300 400; Shot "06-short-swipe-dock"
Start-Sleep 6; Shot "07-dock-gone"
Drag $cx ($h - 10) $cx ($h - 300) 150; Start-Sleep 1; Shot "08-flick-home-after-dock"
Start-Process cmd; Start-Sleep 3; Start-Process notepad; Start-Sleep 3
Drag $cx ($h - 10) $cx ($h - 260) 500 500; Start-Sleep 1; Shot "09-swipe-hold-mission-control"
Drag 270 360 270 120 200; Start-Sleep 1; Shot "09b-card-swiped-away"
[System.Windows.Forms.SendKeys]::SendWait("{ESC}"); Start-Sleep 1
Drag ($cx - 30) ($h - 10) ($cx + 200) ($h - 10) 200; Shot "10-swipe-switch-app"
Tap ($b.Width - 60) 12; Shot "11-status-right-tap"
Tap ($b.Width - 60) 12; Tap 60 12; Shot "12-status-left-tap"
Copy-Item "$dir\macify.log" "$out\macify.log" -ErrorAction SilentlyContinue
