$out = "shots/mac"
. "$PSScriptRoot/common.ps1"
'{"TabletUI":"Off","StartAtLogin":false,"CornerTopLeft":"MissionControl","CornerBottomLeft":"Launchpad"}' | Set-Content "$dir\settings.json"
Start-Process dist\Macify.exe -ArgumentList '--portable','--settings'
Start-Sleep 20; Shot "01-settings-window"
Get-Process Macify | Select-Object -ExpandProperty MainWindowTitle | Out-File "$out/titles.txt"
Shot "02-desktop"
Move $cx ($h - 30); Start-Sleep 1; Shot "03-dock-hover"
Move ($cx - 150) ($h - 30); Start-Sleep 1; Shot "04-dock-hover-left"
Move $cx 300; Start-Sleep 1
Tap 20 12; Shot "05-logo-menu"; Esc; Start-Sleep 1
Tap 70 12; Shot "06-app-menu"; Esc; Start-Sleep 1
Start-Process notepad; Start-Sleep 4; Shot "07-notepad"
Tap 70 12; Shot "08-app-menu-notepad"; Esc; Start-Sleep 1
$np = Get-Process notepad | Select-Object -First 1
Add-Type @"
using System; using System.Runtime.InteropServices;
public static class W { [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int c); }
"@
[W]::ShowWindow($np.MainWindowHandle, 3) | Out-Null; Start-Sleep 2; Shot "09-notepad-maximized"
Move $cx ($h - 1); Start-Sleep 2; Shot "10-dock-reveal-at-edge"
Move $cx 300; Start-Sleep 2; Shot "11-dock-hidden-again"
[W]::ShowWindow($np.MainWindowHandle, 9) | Out-Null; Start-Sleep 1
Move 0 0; Start-Sleep 2; Shot "12-hotcorner-mission-control"
Move $cx 300; Tap $cx 400; Start-Sleep 1; Shot "13-after-mc-click"
Move 0 ($h - 1); Start-Sleep 2; Shot "14-hotcorner-launchpad"
Move $cx 300; Esc; Start-Sleep 1; Shot "15-after-launchpad-esc"
for ($i = 1; $i -le 6; $i++) { Tap ($w - 20 - ($i - 1) * 32) 12; Shot ("16-right-" + $i); Esc; Tap $cx 400; Start-Sleep 1 }
Copy-Item "$dir\macify.log" "$out\macify.log" -ErrorAction SilentlyContinue
Get-Process Macify -ErrorAction SilentlyContinue | Stop-Process -Force
Get-Process notepad -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep 3
