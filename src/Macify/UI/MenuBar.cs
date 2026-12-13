using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Threading;
using Macify.Core;

namespace Macify.UI;

/// <summary>The top menu bar: logo menu, active app name, status icons, Control Centre and clock.</summary>
public sealed class MenuBar
{
    public const double HeightDip = 26;

    readonly Window _win;
    readonly AppBar _appBar;
    readonly StackPanel _left, _right;
    readonly TextBlock _appName, _clock;
    readonly ContentControl _batterySlot, _wifiSlot;
    readonly DispatcherTimer _clockTimer, _statusTimer;
    readonly Shell _shell;
    bool _suppressed;
    IntPtr _appHwnd;

    public MenuBar(Shell shell)
    {
        _shell = shell;
        _win = new Window { AllowsTransparency = true, Background = System.Windows.Media.Brushes.Transparent, Title = "Macify Menu Bar" };
        WinChrome.MakeShellWindow(_win, noActivate: true);
        Backdrop.Attach(_win, () => Theme.BarGradient, 0);

        var grid = new Grid();
        grid.SetResourceReference(Panel.BackgroundProperty, "PanelTint");
        _left = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(10, 0, 0, 0) };
        _right = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 8, 0) };
        grid.Children.Add(_left);
        grid.Children.Add(_right);
        _win.Content = grid;
        TextElementFont(grid);

        // ---- left side
        var logo = Ui.Plain(Ui.Logo(14), null, new Thickness(10, 0, 10, 0));
        logo.Click += (_, _) => Ui.ShowMenu(LogoMenu(), logo, PlacementMode.Bottom, -10, -6);
        _left.Children.Add(logo);

        _appName = Ui.Text("Finder", 13, FontWeights.Bold);
        var appBtn = Ui.Plain(_appName, null, new Thickness(9, 0, 9, 0));
        appBtn.Click += (_, _) => Ui.ShowMenu(AppMenu(), appBtn, PlacementMode.Bottom, -10, -6);
        _left.Children.Add(appBtn);

        var winBtn = Ui.Plain(Ui.Text("Window", 13), null, new Thickness(9, 0, 9, 0));
        winBtn.Click += (_, _) => Ui.ShowMenu(WindowMenu(), winBtn, PlacementMode.Bottom, -10, -6);
        _left.Children.Add(winBtn);

        // ---- right side (left → right)
        var tray = Ui.Plain(Ui.Glyph("", 11), Taskbar.PeekTray, new Thickness(7, 0, 7, 0));
        tray.ToolTip = "Show tray icons";
        _right.Children.Add(tray);

        _batterySlot = new ContentControl();
        var batBtn = Ui.Plain(_batterySlot, () => AppCatalog.Open("ms-settings:batterysaver"), new Thickness(7, 0, 7, 0));
        _right.Children.Add(batBtn);

        _wifiSlot = new ContentControl();
        var wifiBtn = Ui.Plain(_wifiSlot, () => AppCatalog.Open("ms-availablenetworks:"), new Thickness(7, 0, 7, 0));
        _right.Children.Add(wifiBtn);

        var search = Ui.Plain(Ui.Glyph("", 13), () => _shell.ToggleSpotlight(), new Thickness(7, 0, 7, 0));
        _right.Children.Add(search);

        var cc = Ui.Plain(Ui.ControlCenterIcon(), null, new Thickness(7, 0, 7, 0));
        cc.Click += (_, _) => _shell.ToggleControlCenter();
        _right.Children.Add(cc);

        _clock = Ui.Text("", 13);
        var clockBtn = Ui.Plain(_clock, () => _shell.ToggleNotificationCenter(), new Thickness(8, 0, 8, 0));
        _right.Children.Add(clockBtn);

        _appBar = new AppBar(_win, Native.ABE_TOP);
        _appBar.FullscreenChanged += fs => _shell.OnFullscreenHint(fs);

        _clockTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => UpdateClock(), _win.Dispatcher);
        _statusTimer = new DispatcherTimer(TimeSpan.FromSeconds(5), DispatcherPriority.Background, (_, _) => UpdateStatus(), _win.Dispatcher);
    }

    static void TextElementFont(FrameworkElement e)
    {
        e.SetResourceReference(TextElement.FontFamilyProperty, "MacFont");
        e.SetResourceReference(TextElement.ForegroundProperty, "Fg");
    }

    public bool IsVisible => _win.IsVisible;

    public void Show()
    {
        var (b, _, scale) = Native.PrimaryMonitor();
        _win.Left = b.Left / scale; _win.Top = b.Top / scale;
        _win.Width = b.Width / scale; _win.Height = HeightDip;
        _win.Show();
        _appBar.Register((int)Math.Ceiling(HeightDip * scale));
        UpdateClock(); UpdateStatus();
        _clockTimer.Start(); _statusTimer.Start();
    }

    public void Hide()
    {
        _clockTimer.Stop(); _statusTimer.Stop();
        _appBar.Unregister();
        _win.Hide();
    }

    public void Close() { Hide(); _win.Close(); }

    public void SetSuppressed(bool s)
    {
        if (_suppressed == s || !_win.IsLoaded) return;
        _suppressed = s;
        _win.Visibility = s ? Visibility.Hidden : Visibility.Visible;
        if (!s) WinChrome.ToTop(_win);
    }

    // ------------------------------------------------------------------ updates
    public void OnForegroundChanged()
    {
        IntPtr h = WindowTracker.LastExternalForeground;
        _appHwnd = h;
        if (h == IntPtr.Zero) { _appName.Text = "File Explorer"; return; }
        var w = WindowTracker.Describe(h);
        if (w == null) return;
        string name;
        if (w.ExePath.EndsWith("explorer.exe", StringComparison.OrdinalIgnoreCase)) name = "File Explorer";
        else if (w.ExePath.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase) && w.Aumid != null)
            name = AppCatalog.FindByAumid(w.Aumid)?.Name ?? WindowTracker.FriendlyName(w.ExePath, w.Title);
        else name = AppCatalog.FindByExe(w.ExePath)?.Name ?? WindowTracker.FriendlyName(w.ExePath, w.Title);
        _appName.Text = name;
    }

    void UpdateClock()
    {
        var s = Settings.Current;
        var now = DateTime.Now;
        string time = s.Clock24h ? now.ToString(s.ClockSeconds ? "HH:mm:ss" : "HH:mm", CultureInfo.CurrentCulture)
                                 : now.ToString(s.ClockSeconds ? "h:mm:ss tt" : "h:mm tt", CultureInfo.CurrentCulture);
        _clock.Text = s.ClockShowDate ? now.ToString("ddd d MMM", CultureInfo.CurrentCulture) + "   " + time : time;
    }

    void UpdateStatus()
    {
        var (pct, charging, _) = Battery.Get();
        if (pct < 0) _batterySlot.Visibility = Visibility.Collapsed;
        else
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            if (Settings.Current.BatteryPercent) { var t = Ui.Text(pct + "%", 12); t.Margin = new Thickness(0, 0, 5, 0); sp.Children.Add(t); }
            sp.Children.Add(Ui.BatteryIcon(pct, charging));
            _batterySlot.Content = sp;
            _batterySlot.Visibility = Visibility.Visible;
            ((FrameworkElement)_batterySlot.Parent).ToolTip = $"Battery {pct}%{(charging ? " · charging" : "")}";
        }
        var (kind, name, bars) = NetStatus.Get();
        var glyph = kind switch
        {
            NetStatus.Kind.Ethernet => Ui.Glyph("", 14),
            NetStatus.Kind.WiFi => Ui.Glyph(bars switch { <= 1 => "", 2 => "", 3 => "", _ => "" }, 14),
            _ => Ui.Glyph("", 14),
        };
        _wifiSlot.Content = glyph;
        ((FrameworkElement)_wifiSlot.Parent).ToolTip = name;
    }

    static UIElement DimGlyph(string g) { var t = Ui.Glyph(g, 14); t.Opacity = 0.35; return t; }

    // ------------------------------------------------------------------ menus
    ContextMenu LogoMenu()
    {
        string user = Environment.UserName;
        return Ui.Menu(new object[]
        {
            Ui.Item("About This PC", () => new AboutWindow().Show()),
            Ui.Sep(),
            Ui.Item("System Settings…", () => AppCatalog.Open("ms-settings:")),
            Ui.Item("Microsoft Store…", () => AppCatalog.Open("ms-windows-store:")),
            Ui.Sep(),
            Ui.Item("Macify Settings…", () => _shell.OpenSettings(), gesture: "⌘,"),
            Ui.Sep(),
            Ui.Item("Force Quit…", () => AppCatalog.Launch("taskmgr.exe"), gesture: "⌥⌘⎋"),
            Ui.Sep(),
            Ui.Item("Sleep", Power.Sleep),
            Ui.Item("Restart…", () => { if (Confirm("Are you sure you want to restart your computer now?", "Restart")) Power.Restart(); }),
            Ui.Item("Shut Down…", () => { if (Confirm("Are you sure you want to shut down your computer now?", "Shut Down")) Power.ShutDown(); }),
            Ui.Sep(),
            Ui.Item("Lock Screen", Power.Lock),
            Ui.Item($"Log Out {user}…", () => { if (Confirm($"Are you sure you want to log out {user}?", "Log Out")) Power.LogOut(); }),
        });
    }

    static bool Confirm(string text, string title) =>
        MessageBox.Show(text, title, MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK;

    List<AppWindow> AppWindows()
    {
        var current = WindowTracker.Describe(_appHwnd);
        if (current == null) return new List<AppWindow>();
        return WindowTracker.GetAppWindows().Where(w => w.GroupKey == current.GroupKey).ToList();
    }

    ContextMenu AppMenu()
    {
        string name = _appName.Text;
        var cur = WindowTracker.Describe(_appHwnd);
        return Ui.Menu(new object[]
        {
            Ui.Item($"About {name}", () => { if (cur != null && File.Exists(cur.ExePath)) ShowFileProperties(cur.ExePath); }, cur != null),
            Ui.Sep(),
            Ui.Item($"Hide {name}", () => { foreach (var w in AppWindows()) WindowTracker.Minimize(w.Hwnd); }, cur != null, gesture: "⌘H"),
            Ui.Item("Hide Others", () =>
            {
                var mine = AppWindows().Select(w => w.Hwnd).ToHashSet();
                foreach (var w in WindowTracker.GetAppWindows()) if (!mine.Contains(w.Hwnd)) WindowTracker.Minimize(w.Hwnd);
            }, cur != null),
            Ui.Item("Show All", () => { foreach (var w in WindowTracker.GetAppWindows()) if (w.Minimized) Native.ShowWindowAsync(w.Hwnd, Native.SW_RESTORE); }),
            Ui.Sep(),
            Ui.Item($"Quit {name}", () => { foreach (var w in AppWindows()) WindowTracker.Close(w.Hwnd); }, cur != null, gesture: "⌘Q"),
        });
    }

    ContextMenu WindowMenu()
    {
        IntPtr h = _appHwnd;
        var items = new List<object>
        {
            Ui.Item("Minimise", () => WindowTracker.Minimize(h), h != IntPtr.Zero, gesture: "⌘M"),
            Ui.Item("Zoom", () => WindowTracker.ToggleZoom(h), h != IntPtr.Zero),
            Ui.Item("Centre", () => CenterWindow(h), h != IntPtr.Zero),
            Ui.Sep(),
            Ui.Item("Bring All to Front", () => { foreach (var w in AppWindows().AsEnumerable().Reverse()) WindowTracker.Activate(w.Hwnd); }, h != IntPtr.Zero),
            Ui.Item("Mission Control", () => _shell.ShowMissionControl(), gesture: "⌃↑"),
        };
        var wins = AppWindows();
        if (wins.Count > 0) items.Add(Ui.Sep());
        foreach (var w in wins)
            items.Add(Ui.Item(w.Title.Length > 60 ? w.Title[..60] + "…" : w.Title, () => WindowTracker.Activate(w.Hwnd), isChecked: w.Hwnd == h));
        return Ui.Menu(items);
    }

    static void CenterWindow(IntPtr h)
    {
        if (!Native.GetWindowRect(h, out var r)) return;
        if (Native.IsZoomed(h)) return;
        var (_, work, _) = Native.PrimaryMonitor();
        int x = work.Left + (work.Width - r.Width) / 2, y = work.Top + (work.Height - r.Height) / 2;
        Native.SetWindowPos(h, IntPtr.Zero, x, y, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
    }

    static void ShowFileProperties(string path)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            MessageBox.Show($"{info.FileDescription}\n\nVersion {info.ProductVersion}\n{info.CompanyName}\n{info.LegalCopyright}\n\n{path}",
                info.ProductName ?? Path.GetFileName(path), MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch { }
    }
}
