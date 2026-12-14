$out = "shots/tablet"
. "$PSScriptRoot/common.ps1"
'{"TabletUI":"On","StartAtLogin":false,"DebugPager":true}' | Set-Content "$dir\settings.json"
Add-Type -Name Z -Namespace W -MemberDefinition @'
[DllImport("user32.dll")] public static extern IntPtr GetTopWindow(IntPtr h);
[DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr h, uint c);
[DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
[DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, System.Text.StringBuilder s, int n);
[DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetClassName(IntPtr h, System.Text.StringBuilder s, int n);
[DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr h, int i);
[DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr h, int a, out int v, int s);
'@
function ZDump($tag) {
  $lines = @("== $tag")
  $h = [W.Z]::GetTopWindow([IntPtr]::Zero); $n = 0
  while ($h -ne [IntPtr]::Zero -and $n -lt 400) {
    if ([W.Z]::IsWindowVisible($h)) {
      $t = New-Object System.Text.StringBuilder 200; $c = New-Object System.Text.StringBuilder 200
      [void][W.Z]::GetWindowText($h, $t, 200); [void][W.Z]::GetClassName($h, $c, 200)
      $cl = 0; [void][W.Z]::DwmGetWindowAttribute($h, 14, [ref]$cl, 4)
      $ex = '{0:X}' -f [W.Z]::GetWindowLong($h, -20)
      $lines += "$c | $t | ex=$ex cloaked=$cl"
    }
    $h = [W.Z]::GetWindow($h, 2); $n++
  }
  $lines | Add-Content "$out/zorder.txt"
}
Start-Process dist\Macify.exe -ArgumentList '--portable','--startup'
Start-Sleep 25
(New-Object -ComObject Shell.Application).MinimizeAll(); Start-Sleep 3; Shot "01-home"
$cx = [int]($b.Width / 2); $h = $b.Height; $w = $b.Width
Drag ($cx + 250) 300 ($cx - 250) 300 250; Start-Sleep 1; Shot "02-page2-swipe-from-icon"
Drag ($cx - 250) 300 ($cx + 250) 300 250; Start-Sleep 1; Shot "03-page1-back"
Drag 433 120 433 300 250; Start-Sleep 2; Shot "04-swipe-down-search"
Esc; Start-Sleep 1
Drag 119 120 119 120 0 800; Start-Sleep 1; Shot "05-jiggle"
Drag 119 120 433 265 600; Start-Sleep 1; Shot "06-rearranged"
Drag 276 120 $cx 705 700 300; Start-Sleep 2; Shot "07-dropped-on-dock"
Tap ($w - 70) 74; Start-Sleep 1; Shot "08-done"
Drag $cx 705 433 265 700 300; Start-Sleep 2; Shot "08b-dock-icon-to-home"
Tap 119 120; Start-Sleep 6; Shot "09-tap-opens-app"
Drag $cx ($h - 10) $cx ($h - 300) 150; Start-Sleep 2; Shot "10-flick-home"
Start-Process notepad; Start-Sleep 8
Drag $cx ($h - 10) $cx ($h - 260) 500 500; Start-Sleep 1; ZDump "after switcher gesture"; Shot "11-switcher"
Esc; Start-Sleep 1
Drag $cx ($h - 10) $cx ($h - 80) 300 400; Start-Sleep 1; Shot "12-dock-peek"
Start-Process notepad; Start-Sleep 6
Add-Type -Name K -Namespace W -MemberDefinition '[DllImport("user32.dll")] public static extern void keybd_event(byte v, byte s, uint f, UIntPtr e);'
[W.K]::keybd_event(0x5B,0,0,[UIntPtr]::Zero); [W.K]::keybd_event(0x5B,0,2,[UIntPtr]::Zero)
Start-Sleep -Milliseconds 300; Shot "13a-start-just-opened"
Start-Sleep 2; Shot "13b-start-closed-went-home"
"ExpandableTaskbar=" + (Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced' -Name ExpandableTaskbar -ErrorAction SilentlyContinue).ExpandableTaskbar | Out-File "$out\reg.txt"
Start-Process notepad; Start-Sleep 6
[W.K]::keybd_event(0x5B,0,0,[UIntPtr]::Zero); [W.K]::keybd_event(0x44,0,0,[UIntPtr]::Zero); [W.K]::keybd_event(0x44,0,2,[UIntPtr]::Zero); [W.K]::keybd_event(0x5B,0,2,[UIntPtr]::Zero)
Start-Sleep 2; ZDump "after Win+D"; Shot "14-show-desktop-home-back"
Start-Process notepad; Start-Sleep 6
[W.K]::keybd_event(0x5B,0,0,[UIntPtr]::Zero); [W.K]::keybd_event(0x09,0,0,[UIntPtr]::Zero); [W.K]::keybd_event(0x09,0,2,[UIntPtr]::Zero); [W.K]::keybd_event(0x5B,0,2,[UIntPtr]::Zero)
Start-Sleep 1; ZDump "after Win+Tab"; Shot "15-taskview-becomes-switcher"
Esc; Start-Sleep 1
Copy-Item "$dir\macify.log" "$out\macify.log" -ErrorAction SilentlyContinue
Copy-Item "$dir\settings.json" "$out\settings.json" -ErrorAction SilentlyContinue
