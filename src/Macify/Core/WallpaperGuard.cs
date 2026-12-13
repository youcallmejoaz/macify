using System;
using System.IO;
using Microsoft.Win32;

namespace Macify.Core;

/// <summary>
/// Keeps a copy of the user's wallpaper and puts it back if the desktop ever ends up blank (for example after Explorer
/// restarts). Only acts when Windows is set to "Picture" and the picture has gone; solid colour, slideshow and
/// Windows Spotlight are left alone.
/// </summary>
public static class WallpaperGuard
{
    static string BackupFile => Path.Combine(Settings.Dir, "wallpaper-backup");
    static string? _lastPath;
    static DateTime _lastWrite;

    public static void Check()
    {
        if (!Settings.Current.ProtectWallpaper) return;
        try
        {
            if (BackgroundType() != 0) return; // not "Picture"
            string? path = Personalize.CurrentWallpaper();
            bool missing = string.IsNullOrWhiteSpace(path) || !File.Exists(path);
            if (missing)
            {
                if (File.Exists(BackupFile))
                {
                    Log.Info("wallpaper was blank: restoring the saved copy");
                    Native.SystemParametersInfo(Native.SPI_SETDESKWALLPAPER, 0, BackupFile, Native.SPIF_UPDATEINIFILE | Native.SPIF_SENDCHANGE);
                }
                return;
            }
            // remember the current picture (cheap: only copies when it changed)
            var write = File.GetLastWriteTimeUtc(path!);
            if (path == _lastPath && write == _lastWrite && File.Exists(BackupFile)) return;
            var bk = new FileInfo(BackupFile);
            if (bk.Exists && bk.Length == new FileInfo(path!).Length && bk.LastWriteTimeUtc == write) { _lastPath = path; _lastWrite = write; return; }
            Directory.CreateDirectory(Settings.Dir);
            File.Copy(path!, BackupFile, true);
            _lastPath = path; _lastWrite = write;
        }
        catch (Exception ex) { Log.Error("wallpaper guard", ex); }
    }

    /// <summary>0 = picture, 1 = solid colour, 2 = slideshow, 3 = Windows Spotlight.</summary>
    static int BackgroundType()
    {
        try
        {
            using var spot = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\DesktopSpotlight\Settings");
            if (spot?.GetValue("EnabledState") is int on && on == 1) return 3;
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Wallpapers");
            return k?.GetValue("BackgroundType") is int t ? t : 0;
        }
        catch { return -1; }
    }
}
