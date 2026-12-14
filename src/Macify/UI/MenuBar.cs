using System.Windows.Media;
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
    // iPad status bar (tablet mode)
    bool _tablet;
    readonly StackPanel _tabletLeft;
    readonly TextBlock _tabletTime, _tabletDate;
    readonly UIElement _searchBtn, _ccBtn, _clockBtn;
    Point _touchStart;
    bool _touching;
    readonly Grid _grid;
    System.Windows.Threading.DispatcherTimer? _tint;
    int _tintState = -1; // -1 unknown, 0 clear (home), 1 app colour
    uint _tintColor;

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] static extern uint GetPixel(IntPtr dc, int x, int y);

    public MenuBar(Shell shell)
    {
        _shell = shell;
        _win = new Window { AllowsTransparency = true, Background = System.Windows.Media.Brushes.Transparent, Title = "Macify Menu Bar" };
        WinChrome.MakeShellWindow(_win, noActivate: true);
        Backdrop.Attach(_win, () => Theme.BarGradient, 0);

        var grid = _grid = new Grid();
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
        _batterySlot = new ContentControl();
        var batBtn = Ui.Plain(_batterySlot, () => AppCatalog.Open("ms-settings:batterysaver"), new Thickness(7, 0, 7, 0));
        _right.Children.Add(batBtn);

        _wifiSlot = new ContentControl();
        var wifiBtn = Ui.Plain(_wifiSlot, () => AppCatalog.Open("ms-availablenetworks:"), new Thickness(7, 0, 7, 0));
        _right.Children.Add(wifiBtn);

        var search = _searchBtn = Ui.Plain(Ui.Glyph("", 13), () => _shell.ToggleSpotlight(), new Thickness(7, 0, 7, 0));
        _right.Children.Add(search);

        var cc = Ui.Plain(Ui.ControlCenterIcon(), null, new Thickness(7, 0, 7, 0));
        _ccBtn = cc;
        cc.Click += (_, _) => _shell.ToggleControlCenter();
        _right.Children.Add(cc);

        _clock = Ui.Text("", 13);
        var clockBtn = Ui.Plain(_clock, () => _shell.ToggleNotificationCenter(), new Thickness(8, 0, 8, 0));
        _clockBtn = clockBtn;
        _right.Children.Add(clockBtn);

        // ---- iPad status bar: time and date on the left; swipe down on the right for Control Centre, left for Notifications
        _tabletTime = Ui.Text("", 14, FontWeights.SemiBold);
        _tabletDate = Ui.Text("", 13);
        _tabletDate.Margin = new Thickness(8, 0, 0, 0);
        _tabletLeft = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(22, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed, IsHitTestVisible = false };
        _tabletLeft.Children.Add(_tabletTime);
        _tabletLeft.Children.Add(_tabletDate);
        grid.Children.Add(_tabletLeft);
        grid.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (!_tablet) return;
            _touching = true; _touchStart = e.GetPosition(grid); grid.CaptureMouse(); e.Handled = true;
        };
        grid.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (!_tablet || !_touching) return;
            _touching = false; grid.ReleaseMouseCapture(); e.Handled = true;
            // tap or swipe down: right third → Control Centre, elsewhere → Notification Centre (iPad)
            if (_touchStart.X > grid.ActualWidth * 0.66) _shell.ToggleControlCenter(); else _shell.ToggleNotificationCenter();
        };

        _appBar = new AppBar(_win, Native.ABE_TOP);
        _appBar.FullscreenChanged += fs => _shell.OnFullscreenHint(fs);

        // The clock wakes up once a minute (once a second only when seconds are shown).
        _clockTimer = new DispatcherTimer(DispatcherPriority.Background, _win.Dispatcher);
        _clockTimer.Tick += (_, _) => { UpdateClock(); ScheduleClock(); };
        // Battery / network: slow poll, plus an immediate update when Windows reports a change.
        _statusTimer = new DispatcherTimer(TimeSpan.FromSeconds(30), DispatcherPriority.ApplicationIdle, (_, _) => UpdateStatus(), _win.Dispatcher);
        Windows.Networking.Connectivity.NetworkInformation.NetworkStatusChanged += _ => _win.Dispatcher.BeginInvoke(UpdateStatus);
        Microsoft.Win32.SystemEvents.PowerModeChanged += (_, _) => _win.Dispatcher.BeginInvoke(UpdateStatus);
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
        ScheduleClock(); _statusTimer.Start();
    }

    public void Hide()
    {
        _clockTimer.Stop(); _statusTimer.Stop(); _lastStatus = "";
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
        if (h == _appHwnd && h != IntPtr.Zero) return;
        _appHwnd = h;
        string name = "File Explorer";
        if (h != IntPtr.Zero && WindowTracker.Describe(h) is { } w) name = WindowTracker.AppName(w);
        if (_appName.Text != name) _appName.Text = name;
    }

    void ScheduleClock()
    {
        var now = DateTime.Now;
        _clockTimer.Interval = Settings.Current.ClockSeconds
            ? TimeSpan.FromMilliseconds(1005 - now.Millisecond)
            : TimeSpan.FromMilliseconds((60 - now.Second) * 1000 - now.Millisecond + 20);
        _clockTimer.Start();
    }

    /// <summary>Settings changed (clock format etc.).</summary>
    /// <summary>Switch between the Mac menu bar and the iPad status bar.</summary>
    public void SetTablet(bool on)
    {
        if (_tablet == on) return;
        _tablet = on;
        _left.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        _tabletLeft.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        foreach (var e in new[] { _searchBtn, _ccBtn, _clockBtn }) e.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        _right.IsHitTestVisible = !on; // the whole bar becomes one swipe/tap area
        _right.Margin = new Thickness(0, 0, on ? 18 : 8, 0);
        _lastClock = "";
        UpdateClock();

        IntPtr h = new System.Windows.Interop.WindowInteropHelper(_win).Handle;
        if (on)
        {
            _tint ??= new System.Windows.Threading.DispatcherTimer(TimeSpan.FromMilliseconds(900), System.Windows.Threading.DispatcherPriority.Background, (_, _) => UpdateTint(), _win.Dispatcher);
            _tintState = -1;
            UpdateTint();
            _tint.Start();
        }
        else
        {
            _tint?.Stop();
            _tintState = -1;
            _grid.Effect = null;
            _grid.SetResourceReference(Panel.BackgroundProperty, "PanelTint");
            _grid.SetResourceReference(TextElement.ForegroundProperty, "Fg");
            _grid.Resources.Remove("Fg");
            if (h != IntPtr.Zero) Backdrop.SetAccent(h, Theme.BarGradient);
        }
    }

    /// <summary>iPad status bar: clear with white text over the home screen; over an app it takes the colour of the
    /// app's top edge, so the app seems to run right up to the top of the screen.</summary>
    void UpdateTint()
    {
        if (!_tablet || !_win.IsVisible) return;
        IntPtr fg = Native.GetForegroundWindow();
        bool overApp = WindowTracker.IsAppWindow(fg) && !WindowTracker.IsOwn(fg) && !Native.IsIconic(fg);
        IntPtr h = new System.Windows.Interop.WindowInteropHelper(_win).Handle;
        if (!overApp)
        {
            if (_tintState == 0) return;
            _tintState = 0;
            if (h != IntPtr.Zero) Backdrop.Disable(h);
            _grid.Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)); // clear, still touchable
            _grid.Resources["Fg"] = Brushes.White; // every label and icon in the bar reads its colour from "Fg"
            _grid.Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 6, ShadowDepth = 0, Opacity = 0.45 };
            return;
        }
        var (b, _, scale) = Native.PrimaryMonitor();
        int y = b.Top + (int)Math.Ceiling(HeightDip * scale) + 3;
        IntPtr dc = GetDC(IntPtr.Zero);
        if (dc == IntPtr.Zero) return;
        long r = 0, g = 0, bl = 0; int n = 0;
        try
        {
            for (int i = 1; i <= 7; i++)
            {
                uint c = GetPixel(dc, b.Left + b.Width * i / 8, y);
                if (c == 0xFFFFFFFF) continue;
                r += c & 0xFF; g += (c >> 8) & 0xFF; bl += (c >> 16) & 0xFF; n++;
            }
        }
        finally { ReleaseDC(IntPtr.Zero, dc); }
        if (n == 0) return;
        uint avg = (uint)(r / n) | (uint)(g / n) << 8 | (uint)(bl / n) << 16;
        if (_tintState == 1 && avg == _tintColor) return;
        if (_tintState != 1 && h != IntPtr.Zero) Backdrop.Disable(h);
        _tintState = 1; _tintColor = avg;
        var col = Color.FromRgb((byte)(r / n), (byte)(g / n), (byte)(bl / n));
        _grid.Background = new SolidColorBrush(col);
        double lum = 0.2126 * col.R + 0.7152 * col.G + 0.0722 * col.B;
        _grid.Resources["Fg"] = lum > 150 ? Brushes.Black : Brushes.White;
        _grid.Effect = null;
    }

    public void Reload()
    {
        if (!_win.IsVisible) return;
        var (b, _, scale) = Native.PrimaryMonitor();
        _win.Left = b.Left / scale; _win.Top = b.Top / scale; _win.Width = b.Width / scale;
        _appBar.Register((int)Math.Ceiling(HeightDip * scale));
        _lastStatus = ""; UpdateClock(); UpdateStatus(); ScheduleClock();
    }

    /// <summary>Explorer restarted: reserve the top strip again and stay on top.</summary>
    public void Reattach()
    {
        if (!_win.IsVisible) return;
        _appBar.Reattach();
        WinChrome.ToTop(_win);
    }

    string _lastClock = "", _lastStatus = "";

    void UpdateClock()
    {
        var s = Settings.Current;
        var now = DateTime.Now;
        string time = s.Clock24h ? now.ToString(s.ClockSeconds ? "HH:mm:ss" : "HH:mm", CultureInfo.CurrentCulture)
                                 : now.ToString(s.ClockSeconds ? "h:mm:ss tt" : "h:mm tt", CultureInfo.CurrentCulture);
        string text = s.ClockShowDate ? now.ToString("ddd d MMM", CultureInfo.CurrentCulture) + "   " + time : time;
        if (text != _lastClock)
        {
            _clock.Text = text; _lastClock = text;
            _tabletTime.Text = s.Clock24h ? now.ToString("HH:mm", CultureInfo.CurrentCulture) : now.ToString("h:mm", CultureInfo.CurrentCulture);
            _tabletDate.Text = now.ToString("ddd d MMM", CultureInfo.CurrentCulture);
        }
    }

    void UpdateStatus()
    {
        var (pct, charging, _) = Battery.Get();
        var net = NetStatus.Get();
        string sig = $"{pct}|{charging}|{Settings.Current.BatteryPercent}|{net.kind}|{net.name}|{net.bars}";
        if (sig == _lastStatus) return;
        _lastStatus = sig;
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
        var (kind, name, bars) = net;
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
    /// <summary>Recently opened files, from Windows' own Recent list (what Start shows as "Recommended").</summary>
    static MenuItem RecentItems()
    {
        var root = Ui.Item("Recent Items", null);
        try
        {
            string dir = Environment.GetFolderPath(Environment.SpecialFolder.Recent);
            var files = new System.IO.DirectoryInfo(dir).EnumerateFiles("*.lnk")
                .OrderByDescending(f => f.LastWriteTimeUtc).Take(12).ToList();
            foreach (var f in files)
            {
                string path = f.FullName;
                root.Items.Add(Ui.Item(System.IO.Path.GetFileNameWithoutExtension(f.Name), () => AppCatalog.Open(path)));
            }
            if (files.Count > 0) root.Items.Add(Ui.Sep());
            root.Items.Add(Ui.Item("Open Recent Folder", () => AppCatalog.Open(dir)));
        }
        catch { root.Items.Add(Ui.Item("No recent items", null, enabled: false)); }
        return root;
    }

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
            Ui.Item("Launchpad", () => _shell.ToggleLaunchpad(), gesture: "⊞"),
            Ui.Sep(),
            RecentItems(),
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
        var (_, work, _) = Native.QueryPrimaryMonitor();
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
