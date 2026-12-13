$out = "shots/tablet"
. "$PSScriptRoot/common.ps1"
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
Drag 270 360 270 40 200; Start-Sleep 1; Shot "09b-card-swiped-away"
[System.Windows.Forms.SendKeys]::SendWait("{ESC}"); Start-Sleep 1
Drag ($cx - 30) ($h - 10) ($cx + 200) ($h - 10) 200; Shot "10-swipe-switch-app"
Tap ($b.Width - 60) 12; Shot "11-status-right-tap"
Tap ($b.Width - 60) 12; Tap 60 12; Shot "12-status-left-tap"
Copy-Item "$dir\macify.log" "$out\macify.log" -ErrorAction SilentlyContinue
