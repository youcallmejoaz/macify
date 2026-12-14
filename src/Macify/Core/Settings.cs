using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Macify.Core;

public sealed class DockItem
{
    public string Name { get; set; } = "";
    /// <summary>What to launch: an exe/lnk path or "shell:AppsFolder\AUMID".</summary>
    public string Launch { get; set; } = "";
    /// <summary>Exe path used to match running windows (may be empty for Store apps).</summary>
    public string? ExePath { get; set; }
    /// <summary>AppUserModelID used to match running Store apps.</summary>
    public string? Aumid { get; set; }
}

public sealed class Settings
{
    // General
    public bool StartAtLogin { get; set; } = true;
    /// <summary>Skip Windows' delay for login apps (per user, also speeds up other startup apps).</summary>
    public bool InstantStartup { get; set; } = true;
    public bool HideTaskbar { get; set; } = true;
    public string Appearance { get; set; } = "System";   // System | Light | Dark | Auto
    public string LightTime { get; set; } = "07:00";
    public string DarkTime { get; set; } = "19:00";

    // Dock
    public bool DockEnabled { get; set; } = true;
    public double DockIconSize { get; set; } = 48;
    public bool DockMagnify { get; set; } = true;
    public double DockMagnification { get; set; } = 1.7;
    /// <summary>Smart = hide while the front window is maximised or overlaps it; Reserve = windows stop above it; AutoHide.</summary>
    public string DockMode { get; set; } = "Smart";
    /// <summary>Old setting, migrated to DockMode.</summary>
    public bool? DockAutoHide { get; set; }
    public bool DockShowTrash { get; set; } = true;
    public bool DockShowRecents { get; set; } = true;
    public List<DockItem>? Pinned { get; set; }
    /// <summary>Tablet mode: the apps kept on the iPad Home Screen, in order (AppsFolder ids). Null = not set up yet.</summary>
    public List<string>? HomeApps { get; set; }
    /// <summary>Tablet mode: recently opened apps, for App Library Suggestions.</summary>
    public List<string>? RecentApps { get; set; }
    /// <summary>Launchpad arrangement (AppsFolder ids), set by dragging icons in jiggle mode.</summary>
    public List<string>? LaunchpadOrder { get; set; }
    public bool DebugPager { get; set; }

    // Menu bar
    public bool MenuBarEnabled { get; set; } = true;
    public bool ClockShowDate { get; set; } = true;
    public bool Clock24h { get; set; } = false;
    public bool ClockSeconds { get; set; } = false;
    public bool BatteryPercent { get; set; } = false;

    // Spotlight
    public bool SpotlightEnabled { get; set; } = true;
    public bool SpotlightFiles { get; set; } = true;

    // Notifications
    public bool MacNotifications { get; set; } = true;
    public bool FocusMode { get; set; } = false;
    public int BannerSeconds { get; set; } = 5;
    public bool NotificationSound { get; set; } = true;
    /// <summary>AUMID -> original ShowBanner value (-1 = value did not exist). Used to restore Windows banners.</summary>
    public Dictionary<string, int> BannerBackup { get; set; } = new();

    // Mission Control / hot corners
    public bool MissionControlHotkey { get; set; } = true;   // Ctrl+Up
    public string CornerTopLeft { get; set; } = "None";
    public string CornerTopRight { get; set; } = "None";
    public string CornerBottomLeft { get; set; } = "None";
    public string CornerBottomRight { get; set; } = "ShowDesktop";
    public int CornerDelayMs { get; set; } = 250;

    // Keyboard
    public bool MacShortcuts { get; set; } = true;
    public string WinKeyAction { get; set; } = "Launchpad"; // Launchpad | Spotlight | Start
    public bool DockShowLaunchpad { get; set; } = true;
    public bool MacGestures { get; set; } = true;
    public bool MacIcons { get; set; } = true;
    /// <summary>iPad layout when the convertible folds into tablet: "Auto", "On" or "Off".</summary>
    public string TabletUI { get; set; } = "Auto";
    public int GestureBackup3 { get; set; } = -1;
    public int GestureBackup4 { get; set; } = -1;
    public bool GestureBackupSaved { get; set; }

    // Wallpaper / cursors / sounds
    public bool DynamicWallpaper { get; set; } = false;
    public string? WallpaperFolder { get; set; }
    public bool ProtectWallpaper { get; set; } = true;
    public bool CustomCursors { get; set; } = false;
    public string? CursorFolder { get; set; }
    public Dictionary<string, string> CursorBackup { get; set; } = new();
    public bool CustomSounds { get; set; } = false;
    public string? SoundFolder { get; set; }
    public Dictionary<string, string> SoundBackup { get; set; } = new();

    // Quick Look
    public bool QuickLook { get; set; } = true;

    // Taskbar state before Macify touched it (-1 = untouched)
    public int TaskbarStateBackup { get; set; } = -1;
    /// <summary>Windows' own "touch taskbar" setting before tablet mode turned it off: -2 = untouched, -1 = was not set.</summary>
    public int TouchTaskbarBackup { get; set; } = -2;

    // ---------------- persistence ----------------
    public static string Dir { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Macify");
    static string FilePath => Path.Combine(Dir, "settings.json");
    static readonly JsonSerializerOptions Opts = new() { WriteIndented = true };

    public static Settings Current { get; private set; } = new();
    public static event Action? Changed;

    public static void Load()
    {
        try
        {
            if (File.Exists(FilePath))
                Current = JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath), Opts) ?? new Settings();
            if (Current.DockAutoHide == true) Current.DockMode = "AutoHide";
            Current.DockAutoHide = null;
        }
        catch (Exception ex) { Log.Error("settings load", ex); Current = new Settings(); }
    }

    public static void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(Current, Opts));
        }
        catch (Exception ex) { Log.Error("settings save", ex); }
    }

    /// <summary>Save and tell every module to re-read settings.</summary>
    public static void Commit()
    {
        Save();
        Changed?.Invoke();
    }
}

public static class Log
{
    static readonly object Gate = new();
    public static void Info(string msg) => Write("INFO", msg);
    public static void Error(string where, Exception ex) => Write("ERROR", where + ": " + ex);

    static void Write(string level, string msg)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Settings.Dir);
                string path = Path.Combine(Settings.Dir, "macify.log");
                if (File.Exists(path) && new FileInfo(path).Length > 1_000_000) File.Delete(path);
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{level}] {msg}{Environment.NewLine}");
            }
        }
        catch { }
    }
}
