$out = "shots/tablet"
. "$PSScriptRoot/common.ps1"
'{"TabletUI":"On","StartAtLogin":false}' | Set-Content "$dir\settings.json"
Start-Process dist\Macify.exe -ArgumentList '--portable','--startup'
Start-Sleep 25
(New-Object -ComObject Shell.Application).MinimizeAll(); Start-Sleep 3; Shot "01-home"
$cx = [int]($b.Width / 2); $h = $b.Height; $w = $b.Width
# jiggle mode: touch and hold empty space
Drag ($w - 120) ($h / 2) ($w - 120) ($h / 2) 0 900; Start-Sleep 1; Shot "02-jiggle"
Tap ($w - 70) 66; Start-Sleep 1; Shot "03-done"
# App Library: swipe left past the last page
Drag ($cx + 300) ($h / 2) ($cx - 300) ($h / 2) 250; Start-Sleep 2; Shot "04-app-library"
Drag $cx ($h - 200) $cx 200 300; Start-Sleep 1; Shot "05-library-scrolled"
Drag $cx 200 $cx ($h - 200) 300; Start-Sleep 1
Tap 675 260; Start-Sleep 1; Shot "06-category"
Esc; Start-Sleep 1
Tap $cx 76; Start-Sleep 2; Shot "07-search-list"
[System.Windows.Forms.SendKeys]::SendWait("note"); Start-Sleep 1; Shot "08-search-note"
Esc; Start-Sleep 1; Esc; Start-Sleep 1
Drag ($cx - 300) ($h / 2) ($cx + 300) ($h / 2) 250; Start-Sleep 1; Shot "09-back-home"
Drag $cx 200 $cx 400 250; Start-Sleep 2; Shot "10-swipe-down-search"
Esc; Start-Sleep 1
Start-Process notepad; Start-Sleep 8; Shot "11-app"
Drag $cx ($h - 10) $cx ($h - 300) 150; Start-Sleep 2; Shot "12-flick-home"
Start-Process powershell; Start-Sleep 8
Drag $cx ($h - 10) $cx ($h - 260) 500 500; Start-Sleep 1; Shot "13-switcher"
Esc; Start-Sleep 1
Drag $cx ($h - 10) $cx ($h - 80) 300 400; Start-Sleep 1; Shot "14-dock-peek"
Copy-Item "$dir\macify.log" "$out\macify.log" -ErrorAction SilentlyContinue
Copy-Item "$dir\settings.json" "$out\settings.json" -ErrorAction SilentlyContinue
