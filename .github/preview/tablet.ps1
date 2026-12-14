$out = "shots/tablet"
. "$PSScriptRoot/common.ps1"
'{"TabletUI":"On","StartAtLogin":false}' | Set-Content "$dir\settings.json"
Start-Process dist\Macify.exe -ArgumentList '--portable','--startup'
Start-Sleep 20; Shot "01-home"
$cx = [int]($b.Width / 2); $h = $b.Height
Start-Process notepad; Start-Sleep 8; Shot "02-app-open"
Drag $cx ($h - 10) $cx ($h - 300) 150; Start-Sleep 1; Shot "03-flick-home"
Start-Process cmd; Start-Sleep 8
Drag $cx ($h - 10) $cx ($h - 300) 150; Start-Sleep 1; Shot "04-home-with-recents"
Start-Process powershell; Start-Sleep 8
Drag $cx ($h - 10) $cx ($h - 260) 500 500; Start-Sleep 1; Shot "05-switcher"
Drag ($cx + 200) ($h / 2) ($cx - 200) ($h / 2) 250; Start-Sleep 1; Shot "06-switcher-scrolled"
Drag ($cx) ($h / 2) ($cx) 40 200; Start-Sleep 1; Shot "07-switcher-card-closed"
Tap $cx ($h / 2); Start-Sleep 2; Shot "08-switcher-tap-opens"
Drag $cx ($h - 10) $cx ($h - 80) 300 400; Shot "09-dock-peek"
Tap ($b.Width - 60) 12; Start-Sleep 1; Shot "10-control-centre"
Esc; Start-Sleep 1
Tap 60 12; Start-Sleep 1; Shot "11-notifications"
Esc; Start-Sleep 1

# portrait: rotate the display if the driver allows it
Add-Type @"
using System; using System.Runtime.InteropServices;
public static class Rot {
  [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)]
  public struct DEVMODE { [MarshalAs(UnmanagedType.ByValTStr, SizeConst=32)] public string dmDeviceName; public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra; public int dmFields; public int dmPositionX, dmPositionY; public int dmDisplayOrientation, dmDisplayFixedOutput; public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate; [MarshalAs(UnmanagedType.ByValTStr, SizeConst=32)] public string dmFormName; public short dmLogPixels; public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency, dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight; }
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern bool EnumDisplaySettings(string d, int m, ref DEVMODE dm);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int ChangeDisplaySettings(ref DEVMODE dm, int f);
  public static string Portrait() {
    var dm = new DEVMODE(); dm.dmSize = (short)Marshal.SizeOf(dm);
    EnumDisplaySettings(null, -1, ref dm);
    int w = dm.dmPelsWidth; dm.dmPelsWidth = dm.dmPelsHeight; dm.dmPelsHeight = w;
    dm.dmDisplayOrientation = 1; dm.dmFields = 0x80 | 0x80000 | 0x100000;
    int r = ChangeDisplaySettings(ref dm, 0);
    if (r != 0) { dm.dmDisplayOrientation = 0; dm.dmFields = 0x80000 | 0x100000; r = ChangeDisplaySettings(ref dm, 0); return "resize " + r; }
    return "rotate " + r;
  }
}
"@
"portrait: " + [Rot]::Portrait() | Out-File "$out\portrait.txt"
Start-Sleep 6
Add-Type -AssemblyName System.Windows.Forms
$b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds; "$($b.Width)x$($b.Height)" | Out-File -Append "$out\portrait.txt"
$cx = [int]($b.Width / 2); $h = $b.Height
Shot "20-portrait-app"
Drag $cx ($h - 10) $cx ($h - 300) 150; Start-Sleep 2; Shot "21-portrait-home"
Drag $cx ($h - 10) $cx ($h - 260) 500 500; Start-Sleep 1; Shot "22-portrait-switcher"
Esc; Start-Sleep 1
Copy-Item "$dir\macify.log" "$out\macify.log" -ErrorAction SilentlyContinue
