$out = "shots/mac"
. "$PSScriptRoot/common.ps1"
Add-Type @"
using System; using System.Runtime.InteropServices;
public static class W { [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int c); }
"@
function Glide($x1, $y1, $x2, $y2) { for ($i = 0; $i -le 10; $i++) { MoveTo ([int]($x1 + ($x2 - $x1) * $i / 10)) ([int]($y1 + ($y2 - $y1) * $i / 10)); Start-Sleep -Milliseconds 30 } }
'{"TabletUI":"Off","StartAtLogin":false,"CornerTopLeft":"MissionControl","CornerBottomLeft":"Launchpad","DebugPager":true}' | Set-Content "$dir\settings.json"
Start-Process dist\Macify.exe -ArgumentList '--portable','--settings'
Start-Sleep 20; Shot "01-settings-general"
$pages = 'appearance','dock','menubar','spotlight','notifications','missioncontrol','keyboard','wallpaper','cursors','quicklook','about'
for ($i = 0; $i -lt $pages.Count; $i++) { Tap 180 (182 + 34 * $i); Start-Sleep 1; Shot ("02-settings-" + $pages[$i]) }
Glide $cx 300 $cx ($h - 30); Start-Sleep 1; Shot "03-dock-hover-center"
Glide $cx ($h - 30) ($cx - 150) ($h - 30); Start-Sleep 1; Shot "04-dock-hover-left"
Glide ($cx - 150) ($h - 30) $cx 300; Start-Sleep 1; Shot "05-dock-unhover"
Tap 20 12; Start-Sleep 1; Shot "06-logo-menu"; Esc; Start-Sleep 1; Shot "07-logo-menu-after-esc"
Start-Process notepad; Start-Sleep 4; Shot "08-notepad"
Tap 70 12; Start-Sleep 1; Shot "09-app-menu"; Tap $cx 400; Start-Sleep 1; Shot "10-app-menu-after-outside-click"
Tap 146 12; Start-Sleep 1; Shot "11-window-menu"; Esc; Start-Sleep 1
Tap 70 12; Start-Sleep 1; Tap 120 80; Start-Sleep 2; Shot "12-after-hide-notepad"
$np = Get-Process notepad | Select-Object -First 1
[W]::ShowWindow($np.MainWindowHandle, 9) | Out-Null; Start-Sleep 1
[W]::ShowWindow($np.MainWindowHandle, 3) | Out-Null; Start-Sleep 2; Shot "13-notepad-maximized"
Glide $cx 300 $cx ($h - 1); Start-Sleep 2; Shot "14-dock-reveal-at-edge"
Glide $cx ($h - 1) $cx 300; Start-Sleep 2; Shot "15-dock-hidden-again"
[W]::ShowWindow($np.MainWindowHandle, 9) | Out-Null; Start-Sleep 1
Glide 200 200 0 0; Start-Sleep 2; Shot "16-hotcorner-mission-control"
Glide 0 0 $cx 300; Tap $cx 300; Start-Sleep 1; Shot "17-after-mc-click"
Glide $cx 300 0 ($h - 1); Start-Sleep 2; Shot "18-hotcorner-launchpad"
Glide 0 ($h - 1) $cx 300; Esc; Start-Sleep 1; Shot "19-after-launchpad-esc"
RClick 320 735; Start-Sleep 1; Shot "20-dock-rightclick"; Esc; Start-Sleep 1; Shot "21-dock-rightclick-after-esc"
RClick 424 735; Start-Sleep 1; Tap $cx 300; Start-Sleep 1; Shot "21b-dock-rightclick-after-outside-click"
Glide $cx 300 320 735; Start-Sleep 1; Shot "21c-hover-explorer"
Glide 320 735 700 735; Start-Sleep 1; Shot "21d-hover-right-end"
Glide 700 735 320 735; Start-Sleep 1
Tap 320 735; Start-Sleep 1; Shot "22-dock-launch-bounce"; Start-Sleep 4; Shot "23-dock-launched"
Tap 372 735; Start-Sleep 2; Shot "24-dock-launchpad"; Tap ($w - 30) ($h / 2); Start-Sleep 1; Shot "25-launchpad-after-empty-click"
for ($i = 1; $i -le 4; $i++) { Tap ($w - 20 - ($i - 1) * 32) 12; Start-Sleep 1; Shot ("26-right-" + $i); Tap $cx 400; Start-Sleep 1 }
# Launchpad: touchpad paging, wheel notch, jiggle + rearrange
function HWheel($d) { [U]::mouse_event(0x1000, 0, 0, [BitConverter]::ToUInt32([BitConverter]::GetBytes([int]$d), 0), [IntPtr]::Zero) }
function VWheel($d) { [U]::mouse_event(0x0800, 0, 0, [BitConverter]::ToUInt32([BitConverter]::GetBytes([int]$d), 0), [IntPtr]::Zero) }
Esc; Start-Sleep 1
Glide $cx 300 0 ($h - 1); Start-Sleep 2; Glide 0 ($h - 1) $cx 400; Start-Sleep 1; Shot "40-launchpad-page1"
for ($i = 0; $i -lt 6; $i++) { HWheel 30; Start-Sleep -Milliseconds 15 }; Shot "41-launchpad-swipe-partial-springback"
for ($i = 0; $i -lt 20; $i++) { HWheel 30; Start-Sleep -Milliseconds 15 }; Start-Sleep 1; Shot "42-launchpad-swiped-page2"
for ($i = 0; $i -lt 20; $i++) { HWheel -30; Start-Sleep -Milliseconds 15 }; Start-Sleep 1; Shot "43-launchpad-swiped-back"
VWheel -120; Start-Sleep 1; Shot "44-launchpad-wheel-notch-page2"
VWheel 120; Start-Sleep 1
Drag 182 176 182 176 0 900; Start-Sleep 1; Shot "45-launchpad-jiggle"
Drag 182 176 446 176 600; Start-Sleep 1; Shot "46-launchpad-rearranged"
Esc; Start-Sleep 1; Shot "47-launchpad-jiggle-off"
Esc; Start-Sleep 1
Glide $cx 300 0 ($h - 1); Start-Sleep 2; Glide 0 ($h - 1) $cx 400; Start-Sleep 1; Shot "48-launchpad-reopened-order-kept"
Esc; Start-Sleep 1
Copy-Item "$dir\macify.log" "$out\macify.log" -ErrorAction SilentlyContinue
Get-Process Macify -ErrorAction SilentlyContinue | Stop-Process -Force
Get-Process notepad, explorer -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowTitle } | Stop-Process -Force
Start-Sleep 3
