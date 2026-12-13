using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Macify.Core;

/// <summary>Cursors, sounds, time-of-day wallpaper and scheduled dark mode. Everything changed is backed up and restorable.</summary>
public static class Personalize
{
    static DispatcherTimer? _timer;
    static string? _lastWallpaper;

    public static void Start()
    {
        _timer ??= new DispatcherTimer(TimeSpan.FromSeconds(60), DispatcherPriority.ApplicationIdle, (_, _) => Tick(), Dispatcher.CurrentDispatcher);
        _timer.Start();
        Apply();
    }

    public static void Apply()
    {
        var s = Settings.Current;
        if (s.CustomCursors && Directory.Exists(s.CursorFolder)) ApplyCursors(s.CursorFolder!); else RestoreCursors();
        if (s.CustomSounds && Directory.Exists(s.SoundFolder)) ApplySounds(s.SoundFolder!); else RestoreSounds();
        _lastWallpaper = null;
        Tick();
    }

    public static void RestoreAll()
    {
        RestoreCursors();
        RestoreSounds();
    }

    static void Tick()
    {
        var s = Settings.Current;
        // appearance
        switch (s.Appearance)
        {
            case "Light": Theme.SetWindowsDark(false); break;
            case "Dark": Theme.SetWindowsDark(true); break;
            case "Auto":
                var now = DateTime.Now.TimeOfDay;
                TimeSpan light = ParseTime(s.LightTime, new TimeSpan(7, 0, 0)), dark = ParseTime(s.DarkTime, new TimeSpan(19, 0, 0));
                bool isLight = light < dark ? now >= light && now < dark : !(now >= dark && now < light);
                Theme.SetWindowsDark(!isLight);
                break;
        }
        // wallpaper
        if (s.DynamicWallpaper && Directory.Exists(s.WallpaperFolder))
        {
            string? pick = PickWallpaper(s.WallpaperFolder!, DateTime.Now);
            if (pick != null && pick != _lastWallpaper)
            {
                Native.SystemParametersInfo(Native.SPI_SETDESKWALLPAPER, 0, pick, Native.SPIF_UPDATEINIFILE | Native.SPIF_SENDCHANGE);
                _lastWallpaper = pick;
            }
        }
    }

    static TimeSpan ParseTime(string? s, TimeSpan fallback) =>
        TimeSpan.TryParseExact(s ?? "", @"hh\:mm", CultureInfo.InvariantCulture, out var t) ? t : fallback;

    static readonly string[] ImageExt = { ".jpg", ".jpeg", ".png", ".bmp" };

    /// <summary>Files named with a leading hour ("07 sunrise.jpg", "19-dusk.png") switch at that hour; otherwise images split the day evenly.</summary>
    public static string? PickWallpaper(string folder, DateTime when)
    {
        var files = Directory.GetFiles(folder).Where(f => ImageExt.Contains(Path.GetExtension(f).ToLowerInvariant())).OrderBy(f => f).ToList();
        if (files.Count == 0) return null;
        var timed = new List<(int hour, string file)>();
        foreach (var f in files)
        {
            string n = Path.GetFileName(f);
            if (n.Length >= 2 && char.IsDigit(n[0]) && char.IsDigit(n[1]) && int.TryParse(n[..2], out int h) && h < 24) timed.Add((h, f));
        }
        if (timed.Count > 0)
        {
            timed.Sort((a, b) => a.hour.CompareTo(b.hour));
            var current = timed.LastOrDefault(t => t.hour <= when.Hour);
            return current.file ?? timed[^1].file; // before the first hour → last image of the previous day
        }
        int idx = (int)(when.TimeOfDay.TotalMinutes / (1440.0 / files.Count));
        return files[Math.Clamp(idx, 0, files.Count - 1)];
    }

    public static string? CurrentWallpaper()
    {
        var sb = new StringBuilder(520);
        return Native.SystemParametersInfo(Native.SPI_GETDESKWALLPAPER, (uint)sb.Capacity, sb, 0) ? sb.ToString() : null;
    }

    // ------------------------------------------------------------------ cursors
    const string CursorKey = @"HKEY_CURRENT_USER\Control Panel\Cursors";

    static readonly Dictionary<string, string[]> CursorRoles = new()
    {
        ["Arrow"] = new[] { "arrow", "normal", "pointer", "default", "left_ptr" },
        ["Help"] = new[] { "help", "question" },
        ["AppStarting"] = new[] { "appstarting", "working", "progress", "background" },
        ["Wait"] = new[] { "wait", "busy" },
        ["Crosshair"] = new[] { "crosshair", "precision", "cross" },
        ["IBeam"] = new[] { "ibeam", "text", "beam" },
        ["NWPen"] = new[] { "nwpen", "handwriting", "pen" },
        ["No"] = new[] { "no", "unavailable", "not-allowed", "forbidden" },
        ["SizeNS"] = new[] { "sizens", "vertical", "ns-resize", "vert" },
        ["SizeWE"] = new[] { "sizewe", "horizontal", "ew-resize", "horz" },
        ["SizeNWSE"] = new[] { "sizenwse", "dgn1", "diagonal1", "nwse-resize" },
        ["SizeNESW"] = new[] { "sizenesw", "dgn2", "diagonal2", "nesw-resize" },
        ["SizeAll"] = new[] { "sizeall", "move", "all-scroll" },
        ["UpArrow"] = new[] { "uparrow", "alternate", "up" },
        ["Hand"] = new[] { "hand", "link", "pointer_hand" },
        ["Pin"] = new[] { "pin", "location" },
        ["Person"] = new[] { "person" },
    };

    public static int ApplyCursors(string folder)
    {
        var s = Settings.Current;
        var files = Directory.GetFiles(folder).Where(f => f.EndsWith(".cur", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".ani", StringComparison.OrdinalIgnoreCase)).ToList();
        int applied = 0;
        foreach (var (role, names) in CursorRoles)
        {
            string? file = files.FirstOrDefault(f => names.Contains(Path.GetFileNameWithoutExtension(f).ToLowerInvariant()))
                        ?? files.FirstOrDefault(f => names.Any(n => Path.GetFileNameWithoutExtension(f).ToLowerInvariant().Contains(n)));
            if (file == null) continue;
            if (!s.CursorBackup.ContainsKey(role)) s.CursorBackup[role] = Registry.GetValue(CursorKey, role, "") as string ?? "";
            Registry.SetValue(CursorKey, role, file, RegistryValueKind.ExpandString);
            applied++;
        }
        if (applied > 0)
        {
            Settings.Save();
            Native.SystemParametersInfo(Native.SPI_SETCURSORS, 0, (string?)null, Native.SPIF_UPDATEINIFILE | Native.SPIF_SENDCHANGE);
        }
        return applied;
    }

    public static void RestoreCursors()
    {
        var s = Settings.Current;
        if (s.CursorBackup.Count == 0) return;
        foreach (var (role, value) in s.CursorBackup) Registry.SetValue(CursorKey, role, value, RegistryValueKind.ExpandString);
        s.CursorBackup.Clear();
        Settings.Save();
        Native.SystemParametersInfo(Native.SPI_SETCURSORS, 0, (string?)null, Native.SPIF_UPDATEINIFILE | Native.SPIF_SENDCHANGE);
    }

    // ------------------------------------------------------------------ sounds
    const string SchemeRoot = @"HKEY_CURRENT_USER\AppEvents\Schemes\Apps\";

    static readonly Dictionary<string, (string app, string ev)[]> SoundRoles = new()
    {
        ["notification"] = new[] { (".Default", "Notification.Default") },
        ["error"] = new[] { (".Default", "SystemHand"), (".Default", ".Default") },
        ["basso"] = new[] { (".Default", "SystemHand"), (".Default", ".Default") },
        ["asterisk"] = new[] { (".Default", "SystemAsterisk") },
        ["glass"] = new[] { (".Default", "SystemAsterisk") },
        ["exclamation"] = new[] { (".Default", "SystemExclamation") },
        ["funk"] = new[] { (".Default", "SystemExclamation") },
        ["question"] = new[] { (".Default", "SystemQuestion") },
        ["connect"] = new[] { (".Default", "DeviceConnect") },
        ["disconnect"] = new[] { (".Default", "DeviceDisconnect") },
        ["mail"] = new[] { (".Default", "Notification.Mail") },
        ["reminder"] = new[] { (".Default", "Notification.Reminder") },
        ["trash"] = new[] { ("Explorer", "EmptyRecycleBin") },
        ["emptytrash"] = new[] { ("Explorer", "EmptyRecycleBin") },
    };

    public static int ApplySounds(string folder)
    {
        var s = Settings.Current;
        int applied = 0;
        foreach (var file in Directory.GetFiles(folder, "*.wav"))
        {
            string name = Path.GetFileNameWithoutExtension(file).ToLowerInvariant().Replace(" ", "").Replace("_", "").Replace("-", "");
            if (!SoundRoles.TryGetValue(name, out var targets)) continue;
            foreach (var (app, ev) in targets)
            {
                string key = SchemeRoot + app + "\\" + ev + "\\.Current";
                string id = app + "\\" + ev;
                if (!s.SoundBackup.ContainsKey(id)) s.SoundBackup[id] = Registry.GetValue(key, "", "") as string ?? "";
                Registry.SetValue(key, "", file, RegistryValueKind.ExpandString);
                applied++;
            }
        }
        if (applied > 0) Settings.Save();
        return applied;
    }

    public static void RestoreSounds()
    {
        var s = Settings.Current;
        if (s.SoundBackup.Count == 0) return;
        foreach (var (id, value) in s.SoundBackup)
            Registry.SetValue(SchemeRoot + id + "\\.Current", "", value, RegistryValueKind.ExpandString);
        s.SoundBackup.Clear();
        Settings.Save();
    }

    /// <summary>Sound Macify plays for its own notification banners.</summary>
    public static string NotificationSoundPath()
    {
        var s = Settings.Current;
        if (s.CustomSounds && Directory.Exists(s.SoundFolder))
        {
            var f = Directory.GetFiles(s.SoundFolder!, "*.wav").FirstOrDefault(x => Path.GetFileNameWithoutExtension(x).Equals("notification", StringComparison.OrdinalIgnoreCase));
            if (f != null) return f;
        }
        string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        return Path.Combine(win, "Media", "Windows Notify System Generic.wav");
    }

    // ------------------------------------------------------------------ start at login
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static void SetStartAtLogin(bool on)
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey, true);
            if (k == null) return;
            if (on) k.SetValue("Macify", $"\"{Environment.ProcessPath}\"");
            else if (k.GetValue("Macify") != null) k.DeleteValue("Macify");
        }
        catch (Exception ex) { Log.Error("startup", ex); }
    }
}
