using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Macify.Core;
using Microsoft.Win32;

namespace Macify.UI;

/// <summary>Macify Settings, laid out like macOS System Settings: sidebar on the left, grouped cards on the right.</summary>
public sealed class SettingsWindow : Window
{
    readonly Shell _shell;
    readonly StackPanel _sidebar;
    readonly ScrollViewer _content;
    string _page = "General";
    static SettingsWindow? _instance;

    static readonly (string name, string glyph, string color)[] Pages =
    {
        ("General", "", "#8E8E93"),
        ("Appearance", "", "#0A84FF"),
        ("Dock", "", "#30B0C7"),
        ("Menu Bar", "", "#5E5CE6"),
        ("Spotlight", "", "#8E8E93"),
        ("Notifications", "", "#FF453A"),
        ("Mission Control", "", "#34C759"),
        ("Keyboard", "", "#8E8E93"),
        ("Wallpaper", "", "#30B0C7"),
        ("Cursors & Sounds", "", "#FF9F0A"),
        ("Quick Look", "", "#0A84FF"),
        ("About", "", "#8E8E93"),
    };

    public static void Open(Shell shell)
    {
        if (_instance != null) { _instance.Activate(); if (_instance.WindowState == WindowState.Minimized) _instance.WindowState = WindowState.Normal; return; }
        _instance = new SettingsWindow(shell);
        _instance.Closed += (_, _) => _instance = null;
        _instance.Show();
        _instance.Activate();
    }

    SettingsWindow(Shell shell)
    {
        _shell = shell;
        Title = "Macify Settings";
        Width = 820; Height = 620; MinWidth = 700; MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        SetResourceReference(BackgroundProperty, "SettingsBg");
        SetResourceReference(TextElement.FontFamilyProperty, "MacFont");
        SetResourceReference(TextElement.ForegroundProperty, "Fg");
        SourceInitialized += (_, _) =>
        {
            var h = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            int dark = Theme.IsDark ? 1 : 0;
            Native.DwmSetWindowAttribute(h, Native.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, 4);
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(220) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        var side = new Border { Padding = new Thickness(10, 14, 10, 10) };
        side.SetResourceReference(Border.BackgroundProperty, "SettingsSidebar");
        _sidebar = new StackPanel();
        side.Child = new ScrollViewer { Content = _sidebar, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        grid.Children.Add(side);
        _content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(28, 20, 28, 24) };
        Grid.SetColumn(_content, 1);
        grid.Children.Add(_content);
        Content = grid;
        BuildSidebar();
        ShowPage(_page);
        Theme.Changed += () => Dispatcher.BeginInvoke(() => { BuildSidebar(); ShowPage(_page); });
    }

    void BuildSidebar()
    {
        _sidebar.Children.Clear();
        foreach (var (name, glyph, color) in Pages)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var icon = new Border { Width = 22, Height = 22, CornerRadius = new CornerRadius(6), Background = Theme.B(color), Margin = new Thickness(0, 0, 9, 0) };
            var g = Ui.Glyph(glyph, 12); g.Foreground = Brushes.White;
            icon.Child = g;
            row.Children.Add(icon);
            row.Children.Add(Ui.Text(name, 13, null, name == _page ? "AccentFg" : "Fg"));
            var b = new Border { Child = row, Padding = new Thickness(8, 5, 8, 5), CornerRadius = new CornerRadius(7), Margin = new Thickness(0, 1, 0, 1), Cursor = Cursors.Hand, Background = Brushes.Transparent };
            if (name == _page) b.SetResourceReference(Border.BackgroundProperty, "Accent");
            string n = name;
            b.MouseLeftButtonUp += (_, _) => { _page = n; BuildSidebar(); ShowPage(n); };
            _sidebar.Children.Add(b);
        }
    }

    // ------------------------------------------------------------------ building blocks
    StackPanel _page_ = new();
    StackPanel? _group;

    void Header(string title)
    {
        _page_.Children.Add(new TextBlock { Text = title, FontSize = 20, FontWeight = FontWeights.Bold, Margin = new Thickness(2, 0, 0, 14) });
    }

    void Group(string? caption = null)
    {
        if (caption != null) _page_.Children.Add(new TextBlock { Text = caption, FontSize = 12, FontWeight = FontWeights.SemiBold, Opacity = 0.6, Margin = new Thickness(4, 6, 0, 6) });
        _group = new StackPanel();
        var card = new Border { Child = _group, CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 4, 14, 4), Margin = new Thickness(0, 0, 0, 16), BorderThickness = new Thickness(0.5) };
        card.SetResourceReference(Border.BackgroundProperty, "SettingsCard");
        card.SetResourceReference(Border.BorderBrushProperty, "PanelBorder");
        _page_.Children.Add(card);
    }

    void Row(string label, UIElement control, string? help = null)
    {
        if (_group == null) Group();
        if (_group!.Children.Count > 0)
        {
            var sep = new Border { Height = 0.5 };
            sep.SetResourceReference(Border.BackgroundProperty, "Separator");
            _group.Children.Add(sep);
        }
        var g = new Grid { MinHeight = 40 };
        g.ColumnDefinitions.Add(new ColumnDefinition());
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 7, 12, 7) };
        left.Children.Add(new TextBlock { Text = label, FontSize = 13, TextWrapping = TextWrapping.Wrap });
        if (help != null) left.Children.Add(new TextBlock { Text = help, FontSize = 11.5, Opacity = 0.6, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
        g.Children.Add(left);
        if (control is FrameworkElement fe) fe.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(control, 1);
        g.Children.Add(control);
        _group.Children.Add(g);
    }

    void Note(string text)
    {
        _page_.Children.Add(new TextBlock { Text = text, FontSize = 12, Opacity = 0.65, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, -8, 4, 16) });
    }

    void Toggle(string label, Func<Settings, bool> get, Action<Settings, bool> set, string? help = null) =>
        Row(label, Ui.Switch(get(Settings.Current), v => { set(Settings.Current, v); Settings.Commit(); }), help);

    void Choice(string label, string[] values, Func<string, string> display, Func<Settings, string> get, Action<Settings, string> set, string? help = null)
    {
        var cb = new ComboBox();
        foreach (var v in values) cb.Items.Add(new ComboBoxItem { Content = display(v), Tag = v });
        cb.SelectedIndex = Math.Max(0, Array.IndexOf(values, get(Settings.Current)));
        cb.SelectionChanged += (_, _) => { if (cb.SelectedItem is ComboBoxItem i) { set(Settings.Current, (string)i.Tag); Settings.Commit(); } };
        Row(label, cb, help);
    }

    void SliderRow(string label, double min, double max, Func<Settings, double> get, Action<Settings, double> set, string format)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        var valueText = new TextBlock { Width = 44, TextAlignment = TextAlignment.Right, Opacity = 0.7, VerticalAlignment = VerticalAlignment.Center, Text = string.Format(format, get(Settings.Current)) };
        var s = Ui.Slider("ThinSlider", min, max, get(Settings.Current), v => { valueText.Text = string.Format(format, v); });
        s.Width = 200;
        s.PreviewMouseLeftButtonUp += (_, _) => { set(Settings.Current, s.Value); Settings.Commit(); };
        s.LostMouseCapture += (_, _) => { set(Settings.Current, s.Value); Settings.Commit(); };
        sp.Children.Add(s);
        sp.Children.Add(valueText);
        Row(label, sp);
    }

    void FolderRow(string label, Func<Settings, string?> get, Action<Settings, string?> set, string? help = null)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        var path = new TextBlock { Text = get(Settings.Current) ?? "Not set", Opacity = 0.65, MaxWidth = 230, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        sp.Children.Add(path);
        sp.Children.Add(Ui.MacButton("Choose…", () =>
        {
            var dlg = new OpenFolderDialog { Title = label };
            if (dlg.ShowDialog(this) == true) { set(Settings.Current, dlg.FolderName); Settings.Commit(); path.Text = dlg.FolderName; }
        }));
        Row(label, sp, help);
    }

    // ------------------------------------------------------------------ pages
    void ShowPage(string page)
    {
        _page_ = new StackPanel();
        _group = null;
        Header(page);
        switch (page)
        {
            case "General": General(); break;
            case "Appearance": Appearance(); break;
            case "Dock": DockPage(); break;
            case "Menu Bar": MenuBarPage(); break;
            case "Spotlight": SpotlightPage(); break;
            case "Notifications": NotificationsPage(); break;
            case "Mission Control": MissionControlPage(); break;
            case "Keyboard": KeyboardPage(); break;
            case "Wallpaper": WallpaperPage(); break;
            case "Cursors & Sounds": CursorsPage(); break;
            case "Quick Look": QuickLookPage(); break;
            case "About": AboutPage(); break;
        }
        _content.Content = _page_;
        _content.ScrollToTop();
    }

    void General()
    {
        Group();
        Toggle("Open Macify at login", s => s.StartAtLogin, (s, v) => s.StartAtLogin = v);
        Toggle("Start instantly at login", s => s.InstantStartup, (s, v) => s.InstantStartup = v,
            "Windows normally holds back login apps for several seconds. This lets them start as soon as the desktop appears (your other startup apps start sooner too).");
        Note("Macify lives in " + Installer.InstallDir + " and starts with Windows. If it ever crashes, it restarts itself.");
        Toggle("Hide the Windows taskbar", s => s.HideTaskbar, (s, v) => s.HideTaskbar = v,
            "The Dock and menu bar replace it. Tray icons (OneDrive, Discord…) aren't reachable while it's hidden; press Win+B then Enter, or turn this off.");
        Choice("Tablet mode (touch layout)", new[] { "Auto", "On", "Off" },
            v => v switch { "On" => "Always", "Off" => "Never", _ => "When folded into tablet" },
            s => s.TabletUI, (s, v) => s.TabletUI = v,
            "Home screen of apps, status bar, big Dock and a home bar: swipe up to go home, swipe up and hold for Mission Control, swipe sideways to switch apps.");
        Row("Windows edge swipes", new StackPanel { Orientation = Orientation.Horizontal, Children = {
                Ui.MacButton("Turn off", () => EdgeSwipes(false)),
                new Border { Width = 8 },
                Ui.MacButton("Turn on", () => EdgeSwipes(true)) } },
            "Stops Windows' own Notification and Widgets panels from sliding in when a finger swipes in from the screen edge. Windows asks for admin once; sign out and back in for it to apply.");
        Group("Restore");
        Row("Put everything back the way Windows had it", Ui.MacButton("Restore Windows defaults", () =>
        {
            if (MessageBox.Show(this, "Turn off every Macify feature and restore the taskbar, notification banners, cursors and sounds?", "Restore", MessageBoxButton.OKCancel) == MessageBoxResult.OK)
                _shell.RestoreDefaults();
        }));
        Row("Quit Macify", Ui.MacButton("Quit", () => _shell.Quit()), "Everything Macify changed is restored when it quits.");
    }

    void EdgeSwipes(bool on)
    {
        var args = on ? @"delete HKLM\SOFTWARE\Policies\Microsoft\Windows\EdgeUI /v AllowEdgeSwipe /f"
                      : @"add HKLM\SOFTWARE\Policies\Microsoft\Windows\EdgeUI /v AllowEdgeSwipe /t REG_DWORD /d 0 /f";
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("reg.exe", args)
                { UseShellExecute = true, Verb = "runas", WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden });
            p?.WaitForExit(10000);
            if (p is { HasExited: true, ExitCode: 0 } || (on && p is { HasExited: true }))
                MessageBox.Show(this, "Done. Sign out of Windows and back in for it to take effect.", "Edge swipes");
        }
        catch (System.ComponentModel.Win32Exception) { /* admin prompt declined */ }
    }

    void Appearance()
    {
        Group();
        Choice("Appearance", new[] { "System", "Light", "Dark", "Auto" },
            v => v switch { "System" => "Follow Windows", "Auto" => "Auto (by time of day)", _ => v },
            s => s.Appearance, (s, v) => { s.Appearance = v; Personalize.Apply(); });
        var times = Enumerable.Range(0, 48).Select(i => $"{i / 2:00}:{(i % 2) * 30:00}").ToArray();
        Choice("Light from", times, v => v, s => s.LightTime, (s, v) => { s.LightTime = v; Personalize.Apply(); });
        Choice("Dark from", times, v => v, s => s.DarkTime, (s, v) => { s.DarkTime = v; Personalize.Apply(); });
        Note("Auto switches all of Windows (apps and system) between light and dark at the times above.");
        Group("Font");
        Row(Theme.HasSFPro ? "SF Pro is installed and in use" : "SF Pro isn't installed — using Segoe UI",
            new TextBlock { Text = Theme.HasSFPro ? "✓" : "", FontSize = 16 },
            Theme.HasSFPro ? null : "Install the SF Pro font from Apple's developer site, then restart Macify.");
    }

    void DockPage()
    {
        Group();
        Toggle("Show the Dock", s => s.DockEnabled, (s, v) => s.DockEnabled = v);
        SliderRow("Size", 32, 80, s => s.DockIconSize, (s, v) => s.DockIconSize = Math.Round(v), "{0:0}");
        Toggle("Magnification", s => s.DockMagnify, (s, v) => s.DockMagnify = v);
        SliderRow("Magnification amount", 1.2, 2.2, s => s.DockMagnification, (s, v) => s.DockMagnification = Math.Round(v, 2), "{0:0.0}×");
        Choice("Dock behaviour", new[] { "Smart", "Reserve", "AutoHide" },
            v => v switch { "Reserve" => "Always show (windows stop above it)", "AutoHide" => "Automatically hide and show", _ => "Smart (hide when a window covers it)" },
            s => s.DockMode, (s, v) => s.DockMode = v,
            "Smart lets maximised apps fill the whole screen; push the pointer to the bottom edge to bring the Dock back.");
        Toggle("Mac-style app icons", s => s.MacIcons, (s, v) => s.MacIcons = v,
            "Every icon gets the same rounded tile, margin and shadow, like macOS.");
        Toggle("Show Launchpad", s => s.DockShowLaunchpad, (s, v) => s.DockShowLaunchpad = v);
        Toggle("Show Downloads", s => s.DockShowRecents, (s, v) => s.DockShowRecents = v);
        Toggle("Show Recycle Bin", s => s.DockShowTrash, (s, v) => s.DockShowTrash = v);

        Group("Apps in the Dock");
        var pins = Settings.Current.Pinned ?? new List<DockItem>();
        foreach (var p in pins.ToList())
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            sp.Children.Add(Ui.Plain(Ui.Glyph("", 10), () => Move(p, -1), new Thickness(6, 3, 6, 3)));
            sp.Children.Add(Ui.Plain(Ui.Glyph("", 10), () => Move(p, 1), new Thickness(6, 3, 6, 3)));
            sp.Children.Add(Ui.Plain(Ui.Glyph("", 10), () => { pins.Remove(p); Settings.Commit(); ShowPage(_page); }, new Thickness(6, 3, 6, 3)));
            var label = new StackPanel { Orientation = Orientation.Horizontal };
            Row(p.Name, sp, p.Launch);
        }
        var add = new StackPanel { Orientation = Orientation.Horizontal };
        var picker = new ComboBox { MinWidth = 240, IsEditable = true, IsTextSearchEnabled = true };
        foreach (var a in AppCatalog.Apps) picker.Items.Add(new ComboBoxItem { Content = a.Name, Tag = a });
        add.Children.Add(picker);
        add.Children.Add(new Border { Width = 8 });
        add.Children.Add(Ui.MacButton("Add", () =>
        {
            if (picker.SelectedItem is not ComboBoxItem { Tag: CatalogApp a }) return;
            Settings.Current.Pinned ??= new List<DockItem>();
            Settings.Current.Pinned.Add(a.IsStore
                ? new DockItem { Name = a.Name, Launch = a.Launch, Aumid = a.Id }
                : new DockItem { Name = a.Name, Launch = a.ExePath ?? a.Launch, ExePath = a.ExePath, Aumid = a.ExePath == null ? a.Id : null });
            Settings.Commit();
            ShowPage(_page);
        }));
        Row("Add an app", add);
        Note("Tip: drag icons along the Dock to reorder them, drag one up and away to remove it, or drop an .exe or shortcut onto the Dock to add it.");

        void Move(DockItem p, int d)
        {
            int i = pins.IndexOf(p), j = i + d;
            if (j < 0 || j >= pins.Count) return;
            pins.RemoveAt(i); pins.Insert(j, p);
            Settings.Commit(); ShowPage(_page);
        }
    }

    void MenuBarPage()
    {
        Group();
        Toggle("Show the menu bar", s => s.MenuBarEnabled, (s, v) => s.MenuBarEnabled = v);
        Group("Clock");
        Toggle("Show the date", s => s.ClockShowDate, (s, v) => s.ClockShowDate = v);
        Toggle("Use a 24-hour clock", s => s.Clock24h, (s, v) => s.Clock24h = v);
        Toggle("Display the time with seconds", s => s.ClockSeconds, (s, v) => s.ClockSeconds = v);
        Group("Battery");
        Toggle("Show percentage", s => s.BatteryPercent, (s, v) => s.BatteryPercent = v);
        Note("Click the clock for Notification Centre, the two-pill icon for Control Centre, and the logo for the system menu.");
    }

    void SpotlightPage()
    {
        Group();
        Toggle("Enable Spotlight (⌘Space / Alt+Space)", s => s.SpotlightEnabled, (s, v) => s.SpotlightEnabled = v);
        Toggle("Search files and folders", s => s.SpotlightFiles, (s, v) => s.SpotlightFiles = v, "Uses the Windows Search index for your user folder.");
        Note("Spotlight also does maths (try 12*(4+3)) and opens Windows settings pages. ↑↓ to pick, Enter to open, Ctrl+Enter to show the file in Explorer.");
    }

    void NotificationsPage()
    {
        Group();
        Toggle("Mac-style notification banners", s => s.MacNotifications, (s, v) => s.MacNotifications = v,
            "Windows' own pop-ups are switched off per app; notifications still go to the Windows notification list.");
        Row("Status", new TextBlock { Text = _shell.Notifications.Status, Opacity = 0.7, MaxWidth = 300, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Right });
        Toggle("Focus (don't show banners)", s => s.FocusMode, (s, v) => s.FocusMode = v);
        Toggle("Play a sound", s => s.NotificationSound, (s, v) => s.NotificationSound = v);
        SliderRow("Banner time on screen", 2, 15, s => s.BannerSeconds, (s, v) => s.BannerSeconds = (int)Math.Round(v), "{0:0}s");
        Note("Buttons inside notifications (Reply, Snooze…) only work from the Windows notification list (Win+N), not from Macify's banners.");
    }

    void MissionControlPage()
    {
        Group();
        Toggle("Ctrl+↑ Mission Control · Ctrl+↓ App Exposé", s => s.MissionControlHotkey, (s, v) => s.MissionControlHotkey = v);
        Group("Trackpad");
        Toggle("Mac trackpad gestures", s => s.MacGestures, (s, v) => s.MacGestures = v,
            "3 or 4 fingers up: Mission Control · down: App Exposé · left/right: switch desktop · 4-finger pinch: Launchpad · 4-finger spread: show desktop. " +
            "Replaces Windows' 3/4-finger swipes (your settings come back when this is off). If Windows' own swipe still appears, sign out and in once.");
        Group("Hot Corners");
        var acts = HotCorners.Actions;
        Choice("Top-left", acts, HotCorners.Label, s => s.CornerTopLeft, (s, v) => s.CornerTopLeft = v);
        Choice("Top-right", acts, HotCorners.Label, s => s.CornerTopRight, (s, v) => s.CornerTopRight = v);
        Choice("Bottom-left", acts, HotCorners.Label, s => s.CornerBottomLeft, (s, v) => s.CornerBottomLeft = v);
        Choice("Bottom-right", acts, HotCorners.Label, s => s.CornerBottomRight, (s, v) => s.CornerBottomRight = v);
        SliderRow("Delay", 0, 1000, s => s.CornerDelayMs, (s, v) => s.CornerDelayMs = (int)Math.Round(v / 50) * 50, "{0:0}ms");
        Note("Hot corners never fire while a full-screen app or game is in front, or while you're dragging.");
    }

    void KeyboardPage()
    {
        Group();
        Toggle("Mac keyboard shortcuts", s => s.MacShortcuts, (s, v) => s.MacShortcuts = v,
            "The left Alt key sits where ⌘ is on a Mac, so it acts as ⌘. Right Alt / AltGr is untouched.");
        Choice("Windows key opens", new[] { "Launchpad", "Spotlight", "Start" },
            v => v switch { "Start" => "Start menu (Windows default)", _ => v },
            s => s.WinKeyAction, (s, v) => s.WinKeyAction = v,
            "Tapping ⊞ alone opens this instead of Start. ⊞ shortcuts (⊞D, ⊞E, ⊞L, ⊞V, ⊞Shift+S…) still work.");
        Group("Shortcuts");
        foreach (var (k, d) in new[]
        {
            ("Alt + C / V / X / Z / A / S / F / T / W / N…", "Copy, paste, cut, undo, select all, save, find, new tab, close tab, new… (any letter → Ctrl+letter)"),
            ("Alt + Shift + Z", "Redo"),
            ("Alt + Q", "Quit app"),
            ("Alt + H  /  Alt + M", "Hide / minimise window"),
            ("Alt + Space", "Spotlight"),
            ("Alt + `", "Next window of the same app"),
            ("Alt + ← / →", "Start / end of line"),
            ("Alt + ↑ / ↓", "Top / bottom of document"),
            ("Alt + Backspace", "Delete to start of line"),
            ("Alt + Shift + 3", "Screenshot (saved to Pictures)"),
            ("Alt + Shift + 4", "Screenshot of an area"),
            ("Alt + Tab", "Switch apps (unchanged)"),
            ("Ctrl + ↑", "Mission Control"),
        }) Row(k, new TextBlock { Text = d, Opacity = 0.7, MaxWidth = 320, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Right });
        Note("Shortcuts can't reach apps running as administrator unless Macify runs as administrator too. Old-style Alt+letter menu shortcuts are replaced while this is on.");
    }

    void WallpaperPage()
    {
        Group();
        Toggle("Change wallpaper with the time of day", s => s.DynamicWallpaper, (s, v) => s.DynamicWallpaper = v);
        FolderRow("Wallpaper folder", s => s.WallpaperFolder, (s, v) => s.WallpaperFolder = v);
        Group();
        Toggle("Protect my wallpaper", s => s.ProtectWallpaper, (s, v) => s.ProtectWallpaper = v);
        Note("Macify keeps a copy of your picture wallpaper and puts it back if the desktop ever turns blank (for example after Explorer restarts). Solid colour, slideshow and Spotlight are left alone.");
        Note("Name images with the hour they should appear, e.g. “06 dawn.jpg”, “12 day.jpg”, “18 dusk.jpg”, “21 night.jpg”. Without hour prefixes the images split the day evenly in name order.");
        Row("Apply now", Ui.MacButton("Apply", () => Personalize.Apply()));
    }

    void CursorsPage()
    {
        Group("Cursors");
        Toggle("Use custom cursors", s => s.CustomCursors, (s, v) => s.CustomCursors = v);
        FolderRow("Cursor folder (.cur / .ani)", s => s.CursorFolder, (s, v) => s.CursorFolder = v);
        Note("Files are matched by name: arrow/normal, text/ibeam, link/hand, busy/wait, working, unavailable, move, vertical, horizontal, dgn1, dgn2, precision, handwriting, help, alternate. Most macOS-style cursor packs for Windows already use these names.");
        Group("Sounds");
        Toggle("Use custom system sounds", s => s.CustomSounds, (s, v) => s.CustomSounds = v);
        FolderRow("Sound folder (.wav)", s => s.SoundFolder, (s, v) => s.SoundFolder = v);
        Note("Name files: notification, error (or basso), glass (or asterisk), funk (or exclamation), question, connect, disconnect, mail, reminder, trash. “notification.wav” is also what Macify's banners play.");
        Row("Apply now", Ui.MacButton("Apply", () => Personalize.Apply()));
    }

    void QuickLookPage()
    {
        Group();
        Toggle("Start QuickLook with Macify", s => s.QuickLook, (s, v) => s.QuickLook = v,
            "Press Space on a file in File Explorer to preview it, like Finder.");
        Row("Status", new TextBlock { Text = QuickLook.IsInstalled ? (QuickLook.IsRunning ? "Installed · running" : "Installed") : "Not installed", Opacity = 0.7 });
        if (!QuickLook.IsInstalled) Row("Install QuickLook (free, open source)", Ui.MacButton("Install with winget", QuickLook.Install));
    }

    void AboutPage()
    {
        Group();
        Row("Macify", new TextBlock { Text = "Version " + (typeof(SettingsWindow).Assembly.GetName().Version?.ToString(3) ?? "1.0"), Opacity = 0.7 });
        Row("Settings file", Ui.MacButton("Show", () => AppCatalog.Open(Settings.Dir)));
        Row("Log file", Ui.MacButton("Open", () => AppCatalog.Open(Path.Combine(Settings.Dir, "macify.log"))));
        Note("Macify styles Windows to look and feel like macOS. It doesn't modify system files; every change it makes is restored when it quits or when you press Restore Windows defaults.");
    }
}

/// <summary>"About This PC" window in the style of About This Mac.</summary>
public sealed class AboutWindow : Window
{
    public AboutWindow()
    {
        Title = "About This PC";
        Width = 300; SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        SetResourceReference(BackgroundProperty, "SettingsBg");
        SetResourceReference(TextElement.FontFamilyProperty, "MacFont");
        SetResourceReference(TextElement.ForegroundProperty, "Fg");
        SourceInitialized += (_, _) =>
        {
            var h = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            int dark = Theme.IsDark ? 1 : 0;
            Native.DwmSetWindowAttribute(h, Native.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, 4);
        };
        var sp = new StackPanel { Margin = new Thickness(24, 24, 24, 24) };
        var logo = new Border { Width = 84, Height = 84, CornerRadius = new CornerRadius(20), Margin = new Thickness(0, 0, 0, 14) };
        logo.Background = new LinearGradientBrush(Color.FromRgb(0x0A, 0x84, 0xFF), Color.FromRgb(0x5E, 0x5C, 0xE6), 45);
        var l = Ui.Logo(44);
        if (l is TextBlock tb) tb.Foreground = Brushes.White;
        if (l is FrameworkElement fe) { fe.HorizontalAlignment = HorizontalAlignment.Center; fe.VerticalAlignment = VerticalAlignment.Center; }
        logo.Child = l;
        sp.Children.Add(logo);
        sp.Children.Add(new TextBlock { Text = Environment.MachineName, FontSize = 20, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center });
        sp.Children.Add(new TextBlock { Text = SysInfo.WindowsVersion(), FontSize = 11.5, Opacity = 0.6, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 2, 0, 16), TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center });
        void Line(string k, string v)
        {
            if (string.IsNullOrWhiteSpace(v)) return;
            var g = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            g.Children.Add(new TextBlock { Text = k, FontWeight = FontWeights.SemiBold, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 10, 0) });
            var t = new TextBlock { Text = v, FontSize = 12, Opacity = 0.75, TextWrapping = TextWrapping.Wrap };
            Grid.SetColumn(t, 1);
            g.Children.Add(t);
            sp.Children.Add(g);
        }
        Line("Processor", SysInfo.Cpu());
        Line("Graphics", SysInfo.Gpu());
        Line("Memory", SysInfo.Memory());
        Line("Storage", SysInfo.Storage());
        var (b, _, scale) = Native.PrimaryMonitor();
        Line("Display", $"{b.Width} × {b.Height} ({scale * 100:0}% scale)");
        var btn = Ui.MacButton("More Info…", () => AppCatalog.Open("ms-settings:about"));
        btn.Margin = new Thickness(0, 16, 0, 0);
        btn.HorizontalAlignment = HorizontalAlignment.Center;
        sp.Children.Add(btn);
        Content = sp;
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
    }
}
