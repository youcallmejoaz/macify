using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Macify.Core;

namespace Macify.UI;

/// <summary>
/// The Dock. One small transparent window sized to the Dock itself (plus room for magnification);
/// icons are placed by hand on a Canvas so magnifying never triggers a layout pass or a window resize.
/// Modes: "Smart" (hide while the front window overlaps or is maximised), "Reserve" (windows stop above it), "AutoHide".
/// </summary>
public sealed class DockBar
{
    const double PadX = 6, PadTop = 5, DotArea = 9, Spacing = 5, SepWidth = 13, LabelRoom = 40, Radius = 17;
    const string TrashId = "::{645FF040-5081-101B-9F08-00AA002F954E}";

    readonly Window _win;
    readonly Canvas _canvas;
    readonly Border _bg;
    readonly Rectangle _hitArea;
    readonly Border _label;
    readonly TextBlock _labelText;
    readonly TranslateTransform _slide = new();
    readonly DispatcherTimer _refreshDebounce, _safetyRefresh, _modeTimer, _bounceCheck;
    AppBar? _appBar;

    readonly List<Tile> _tiles = new();
    readonly List<string> _runningOrder = new();
    double _mouseX = double.NaN;
    bool _animating, _suppressed, _hidden, _menuOpen;
    TimeSpan _lastFrame;
    DateTime _leftAt = DateTime.MaxValue;
    long _trashCount = -1;
    double _winW, _winH, _scale = 1;
    Native.RECT _screen;

    // drag-reorder state
    Tile? _pressTile;
    Point _pressPoint;
    bool _dragging;

    static Settings S => Settings.Current;
    // tablet mode: big iPad-style icons, no magnification, hides over apps and peeks on a home-bar swipe
    bool _tablet;
    DateTime _peekUntil = DateTime.MinValue;
    double Gap => _tablet ? 24 : 5; // tablet: sit above the home bar, never on it
    double _tabletBase = 64;
    double Base => _tablet ? _tabletBase : S.DockIconSize;
    double Mag => _tablet ? 1.0 : S.DockMagnify ? S.DockMagnification : 1.0;
    double BgHeight => PadTop + Base + DotArea;
    string Mode => _tablet ? "Smart" : S.DockMode;

    sealed class Tile
    {
        public string Kind = "app";       // app | launchpad | sep | trash | downloads
        public string Key = "";
        public string Name = "";
        public DockItem? Pinned;
        public List<AppWindow> Windows = new();
        public Image Img = null!;
        public Ellipse Dot = null!;
        public Border? Line;
        public TranslateTransform Bounce = new();
        public double Size, Target, X;
        public bool Removing;               // shrinking away after its app quit
        public DateTime BounceStart = DateTime.MinValue;
        public int BounceBaseCount;
        public double Width(double size) => Kind == "sep" ? SepWidth : size + Spacing;
    }

    public DockBar()
    {
        _win = new Window { AllowsTransparency = true, Background = Brushes.Transparent, Title = "Macify Dock", AllowDrop = true };
        WinChrome.MakeShellWindow(_win, noActivate: true);
        _canvas = new Canvas { RenderTransform = _slide, ClipToBounds = false };
        _win.Content = _canvas;

        _hitArea = new Rectangle { Fill = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)) };
        _canvas.Children.Add(_hitArea);

        _bg = new Border { CornerRadius = new CornerRadius(Radius), BorderThickness = new Thickness(0.7), SnapsToDevicePixels = true };
        _bg.SetResourceReference(Border.BackgroundProperty, "DockBg");
        _bg.SetResourceReference(Border.BorderBrushProperty, "DockBorder");
        _canvas.Children.Add(_bg);

        _labelText = Ui.Text("", 13);
        _label = new Border { Child = _labelText, CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 3, 10, 4), BorderThickness = new Thickness(0.5), Visibility = Visibility.Hidden, IsHitTestVisible = false };
        _label.SetResourceReference(Border.BackgroundProperty, "MenuBg");
        _label.SetResourceReference(Border.BorderBrushProperty, "PanelBorder");
        Panel.SetZIndex(_label, 100);
        _canvas.Children.Add(_label);

        _canvas.MouseMove += (_, e) =>
        {
            if (_pressTile != null)
            {
                if (e.LeftButton != MouseButtonState.Pressed) { CancelPress(); return; }
                DragMove(e.GetPosition(_canvas)); return;
            }
            _mouseX = e.GetPosition(_canvas).X;
            var over = ColumnTile(e.GetPosition(_canvas));
            if (over != null && (over != _labelTile || _label.Visibility != Visibility.Visible) && !_tablet) ShowLabel(over);
            StartAnimating();
        };
        _canvas.MouseLeave += (_, _) => { if (_dragging) return; _mouseX = double.NaN; _label.Visibility = Visibility.Hidden; StartAnimating(); };
        _canvas.MouseLeftButtonUp += (_, e) => OnRelease(e.GetPosition(_canvas));
        _canvas.LostMouseCapture += (_, _) => { if (_pressTile != null && !_releasing) CancelPress(); };
        // clicks between icons land on the background or the hit strip: give them to the icon of that column
        foreach (var gapTarget in new FrameworkElement[] { _bg, _hitArea })
        {
            gapTarget.MouseRightButtonUp += (_, e) => { var ct = ColumnTile(e.GetPosition(_canvas)); if (ct != null) ShowContextMenu(ct); else ShowDockMenu(); e.Handled = true; };
            gapTarget.MouseLeftButtonDown += (_, e) => { var ct = ColumnTile(e.GetPosition(_canvas)); if (ct != null) Press(ct, e); };
        }
        _win.DragOver += (_, e) =>
        {
            bool overTrash = VisualTreeHelper.HitTest(_canvas, e.GetPosition(_canvas))?.VisualHit is Image im && _tiles.Any(t => t.Kind == "trash" && t.Img == im);
            e.Effects = !e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.None : overTrash ? DragDropEffects.Move : DragDropEffects.Link;
            e.Handled = true;
        };
        _win.Drop += OnDrop;

        _refreshDebounce = new DispatcherTimer(TimeSpan.FromMilliseconds(150), DispatcherPriority.Background, (_, _) => { _refreshDebounce!.Stop(); Refresh(false); }, _win.Dispatcher);
        _safetyRefresh = new DispatcherTimer(TimeSpan.FromSeconds(5), DispatcherPriority.ApplicationIdle, (_, _) => Refresh(false), _win.Dispatcher);
        // while an icon bounces, look for the new window a bit more often than the safety refresh
        _bounceCheck = new DispatcherTimer(TimeSpan.FromMilliseconds(700), DispatcherPriority.Background, (_, _) => Refresh(false), _win.Dispatcher);
        _modeTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(120), DispatcherPriority.Background, (_, _) => ModeTick(), _win.Dispatcher);
        Theme.Changed += () => { foreach (var t in _tiles) if (t.Kind == "trash") t.Img.Source = TrashIcon(force: true); };
        AppCatalog.Loaded += () => Refresh(true);
    }

    // ------------------------------------------------------------------ lifecycle
    public bool IsVisible => _win.IsVisible;

    public void Show()
    {
        S.Pinned ??= DefaultPins();
        _win.Show();
        Reload();
        _safetyRefresh.Start();
    }

    public void Hide()
    {
        _safetyRefresh.Stop();
        _modeTimer.Stop();
        _appBar?.Unregister();
        _win.Hide();
    }

    public void Close() { Hide(); _win.Close(); }

    /// <summary>Settings changed (size, magnification, mode, items).</summary>
    public void Reload()
    {
        var (b, _, scale) = Native.PrimaryMonitor();
        _screen = b; _scale = scale;
        Refresh(true);
        ApplyMode();
    }

    /// <summary>Something changed in the window list; refresh soon (coalesces bursts of events).</summary>
    public void RequestRefresh()
    {
        _refreshDebounce.Stop();
        _refreshDebounce.Start();
    }

    /// <summary>Explorer restarted: reserve space again if needed and stay on top.</summary>
    public void Reattach()
    {
        if (!_win.IsVisible) return;
        _appBar?.Reattach();
        if (!_suppressed) WinChrome.ToTop(_win);
        RequestRefresh();
    }

    public void SetTablet(bool on)
    {
        if (_tablet == on) return;
        _tablet = on;
        _bg.CornerRadius = new CornerRadius(on ? 26 : Radius);
        _peekUntil = DateTime.MinValue;
        Reload();
    }

    /// <summary>Show the Dock for a few seconds over a full-screen app (iPad: short swipe up from the bottom).</summary>
    public void Peek()
    {
        _peekUntil = DateTime.Now.AddSeconds(4);
        _leftAt = DateTime.MaxValue;
        SetHidden(false);
    }

    public void SetSuppressed(bool suppressed)
    {
        if (_suppressed == suppressed) return;
        _suppressed = suppressed;
        if (suppressed) CancelPress();
        _win.Visibility = suppressed ? Visibility.Hidden : Visibility.Visible;
        if (!suppressed) { WinChrome.ToTop(_win); RequestRefresh(); }
    }

    void ApplyMode()
    {
        if (Mode == "Reserve")
        {
            _appBar ??= new AppBar(_win, Native.ABE_BOTTOM);
            _appBar.Register((int)Math.Ceiling((BgHeight + Gap) * _scale));
            _modeTimer.Stop();
            SetHidden(false, animate: false);
        }
        else
        {
            _appBar?.Unregister();
            _modeTimer.Start();
            ModeTick();
        }
    }

    // ------------------------------------------------------------------ smart hide / auto hide
    void ModeTick()
    {
        if (_suppressed || _dragging || _menuOpen) return;
        if (DateTime.Now < _peekUntil) { SetHidden(false); return; }
        bool pointerOver = PointerOverDock(out bool atEdge);
        // a finger leaves the pointer parked where it last touched: in tablet mode only a press counts as "over"
        if (_tablet && (Native.GetAsyncKeyState(0x01) & 0x8000) == 0) { pointerOver = false; atEdge = false; }
        bool wantHidden = _tablet ? AppInFront() : Mode == "AutoHide" || FrontWindowOverlaps();
        if (!wantHidden) { _leftAt = DateTime.MaxValue; SetHidden(false); return; }
        if (_hidden)
        {
            if (atEdge && (Native.GetAsyncKeyState(0x01) & 0x8000) == 0) { _leftAt = DateTime.MaxValue; SetHidden(false); }
            return;
        }
        if (pointerOver) { _leftAt = DateTime.MaxValue; return; }
        if (_leftAt == DateTime.MaxValue) { _leftAt = DateTime.Now; return; }
        if ((DateTime.Now - _leftAt).TotalMilliseconds > 500) SetHidden(true);
    }

    bool PointerOverDock(out bool atEdge)
    {
        atEdge = false;
        if (!Native.GetCursorPos(out var p)) return false;
        double cx = (_screen.Left + _screen.Right) / 2.0;
        double half = (_bg.Width / 2 + 24) * _scale;
        bool inX = p.X >= cx - half && p.X <= cx + half;
        atEdge = p.X >= _screen.Left && p.X < _screen.Right && p.Y >= _screen.Bottom - 2;
        double top = _screen.Bottom - (double.IsNaN(_mouseX) ? BgHeight + Gap : Base * Mag + DotArea + Gap) * _scale - 6;
        return inX && p.Y >= top && p.Y < _screen.Bottom;
    }

    /// <summary>Tablet: the Dock hides only while a real app is on screen in front; on the home screen it always shows,
    /// whatever shell window (Start, Task View, a dialog) took the focus last.</summary>
    static bool AppInFront()
    {
        IntPtr fg = Native.GetForegroundWindow();
        if (fg == IntPtr.Zero || WindowTracker.IsOwn(fg)) fg = WindowTracker.LastExternalForeground;
        return fg != IntPtr.Zero && Native.IsWindowVisible(fg) && !Native.IsIconic(fg) && !Native.IsCloaked(fg) && WindowTracker.IsAppWindow(fg);
    }

    /// <summary>Tablet watchdog: on the home screen the Dock must be there.</summary>
    public void EnsureOnHome()
    {
        if (!_tablet || _dragging || _menuOpen || AppInFront()) return;
        if (_suppressed) SetSuppressed(false);
        if (_hidden) SetHidden(false);
        if (!_win.IsVisible) _win.Show();
    }

    /// <summary>True when the front app window is maximised or covers the Dock's area.</summary>
    bool FrontWindowOverlaps()
    {
        IntPtr fg = Native.GetForegroundWindow();
        if (fg == IntPtr.Zero || WindowTracker.IsOwn(fg)) fg = WindowTracker.LastExternalForeground;
        if (fg == IntPtr.Zero || Native.IsIconic(fg) || !Native.IsWindowVisible(fg)) return false;
        string cls = Native.GetClass(fg);
        if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd") return false;
        var mon = Native.MonitorBoundsFor(fg);
        if (mon.Left != _screen.Left || mon.Top != _screen.Top || mon.Right != _screen.Right || mon.Bottom != _screen.Bottom) return false;
        if (Native.IsZoomed(fg)) return true;
        if (!Native.GetWindowRect(fg, out var r)) return false;
        double dockTop = _screen.Bottom - (BgHeight + Gap) * _scale;
        double cx = (_screen.Left + _screen.Right) / 2.0, half = _bg.Width / 2 * _scale;
        return r.Bottom > dockTop && r.Right > cx - half && r.Left < cx + half;
    }

    void SetHidden(bool hidden, bool animate = true)
    {
        if (_hidden == hidden) return;
        _hidden = hidden;
        if (hidden) { _label.Visibility = Visibility.Hidden; _mouseX = double.NaN; ComputeTargets(); SnapSizes(); }
        double to = hidden ? _winH : 0;
        if (!animate) { _slide.BeginAnimation(TranslateTransform.YProperty, null); _slide.Y = to; return; }
        var a = new DoubleAnimation(to, TimeSpan.FromMilliseconds(hidden ? 200 : 170))
        { EasingFunction = new CubicEase { EasingMode = hidden ? EasingMode.EaseIn : EasingMode.EaseOut } };
        Timeline.SetDesiredFrameRate(a, 60);
        _slide.BeginAnimation(TranslateTransform.YProperty, a);
        if (!hidden) WinChrome.ToTop(_win);
    }

    // ------------------------------------------------------------------ data
    static List<DockItem> DefaultPins()
    {
        var list = new List<DockItem>();
        string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        list.Add(new DockItem { Name = "File Explorer", Launch = System.IO.Path.Combine(win, "explorer.exe"), ExePath = System.IO.Path.Combine(win, "explorer.exe") });
        foreach (var (name, rel) in new[] { ("Microsoft Edge", @"Microsoft\Edge\Application\msedge.exe"), ("Google Chrome", @"Google\Chrome\Application\chrome.exe") })
        {
            foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) })
            {
                string p = System.IO.Path.Combine(root, rel);
                if (File.Exists(p)) { list.Add(new DockItem { Name = name, Launch = p, ExePath = p }); break; }
            }
        }
        const string settingsAumid = "windows.immersivecontrolpanel_cw5n1h2txyewy!microsoft.windows.immersivecontrolpanel";
        list.Add(new DockItem { Name = "Settings", Launch = @"shell:AppsFolder\" + settingsAumid, Aumid = settingsAumid });
        return list;
    }

    static bool Matches(DockItem pin, AppWindow w) =>
        (!string.IsNullOrEmpty(pin.ExePath) && pin.ExePath.Equals(w.ExePath, StringComparison.OrdinalIgnoreCase)) ||
        (!string.IsNullOrEmpty(pin.Aumid) && pin.Aumid.Equals(w.Aumid, StringComparison.OrdinalIgnoreCase));

    public void Refresh() => Refresh(false);

    void Refresh(bool force)
    {
        if (_dragging || !_win.IsVisible) return;
        var windows = WindowTracker.GetAppWindows();
        var pins = S.Pinned ?? new List<DockItem>();
        var claimed = new HashSet<IntPtr>();

        if (_tablet) { RefreshTablet(windows, pins, force); return; }
        var model = new List<Tile>();
        foreach (var pin in pins)
        {
            var ws = windows.Where(w => Matches(pin, w)).ToList();
            foreach (var w in ws) claimed.Add(w.Hwnd);
            model.Add(new Tile { Key = "pin:" + pin.Launch, Name = pin.Name, Pinned = pin, Windows = ws });
        }
        if (S.DockShowLaunchpad) model.Insert(Math.Min(1, model.Count), new Tile { Kind = "launchpad", Key = "launchpad", Name = "Launchpad" });
        var groups = new Dictionary<string, List<AppWindow>>();
        foreach (var w in windows)
        {
            if (claimed.Contains(w.Hwnd)) continue;
            if (!groups.TryGetValue(w.GroupKey, out var l)) groups[w.GroupKey] = l = new List<AppWindow>();
            l.Add(w);
        }
        _runningOrder.RemoveAll(k => !groups.ContainsKey(k));
        foreach (var k in groups.Keys) if (!_runningOrder.Contains(k)) _runningOrder.Add(k);
        foreach (var k in _runningOrder)
            model.Add(new Tile { Key = "run:" + k, Name = WindowTracker.AppName(groups[k][0]), Windows = groups[k] });
        if (S.DockShowRecents || S.DockShowTrash) model.Add(new Tile { Kind = "sep", Key = "sep" });
        if (S.DockShowRecents) model.Add(new Tile { Kind = "downloads", Key = "downloads", Name = "Downloads" });
        if (S.DockShowTrash) model.Add(new Tile { Kind = "trash", Key = "trash", Name = "Recycle Bin" });

        var seen = new HashSet<string>();
        foreach (var m in model) { string k = m.Key; int n = 1; while (!seen.Add(m.Key)) m.Key = k + "#" + n++; }

        var liveTiles = _tiles.Where(t => !t.Removing).ToList();
        bool same = !force && model.Count == liveTiles.Count && model.Select(t => t.Key).SequenceEqual(liveTiles.Select(t => t.Key));
        if (same)
        {
            for (int i = 0; i < model.Count; i++)
            {
                var t = liveTiles[i];
                t.Windows = model[i].Windows;
                t.Name = model[i].Name;
                t.Pinned = model[i].Pinned;
                double o = t.Windows.Count > 0 ? 1 : 0;
                if (t.Dot.Opacity != o) t.Dot.Opacity = o;
                if (t.Kind == "trash") UpdateTrash(t);
            }
            CheckBounces();
            return;
        }
        Rebuild(model, force);
        CheckBounces();
    }

    /// <summary>iPad Dock: your pinned apps, a divider, the three most recently used other apps and the app library
    /// (Launchpad). Icons shrink to fit the screen width (portrait too); no running dots.</summary>
    void RefreshTablet(List<AppWindow> windows, List<DockItem> pins, bool force)
    {
        var claimed = new HashSet<IntPtr>();
        var model = new List<Tile>();
        foreach (var pin in pins)
        {
            var ws = windows.Where(w => Matches(pin, w)).ToList();
            foreach (var w in ws) claimed.Add(w.Hwnd);
            model.Add(new Tile { Key = "pin:" + pin.Launch, Name = pin.Name, Pinned = pin, Windows = ws });
        }
        // tablet: only the apps you put in the Dock, nothing else, sized to always fit the screen
        double screenW = _screen.Width / _scale, room = screenW - 48 - PadX * 2;
        int n = Math.Max(1, model.Count);
        double size = Math.Min(Math.Max(S.DockIconSize, 64), room / n - Spacing);
        while (size < 44 && model.Count > 1)
        {
            model.RemoveAt(model.Count - 1); n--;
            size = Math.Min(Math.Max(S.DockIconSize, 64), room / Math.Max(1, n) - Spacing);
        }
        size = Math.Floor(Math.Max(size, 40));

        bool resized = Math.Abs(size - _tabletBase) > 0.5;
        _tabletBase = size;
        var live = _tiles.Where(t => !t.Removing).ToList();
        if (!force && !resized && model.Select(t => t.Key).SequenceEqual(live.Select(t => t.Key)))
        {
            for (int i = 0; i < model.Count; i++) { live[i].Windows = model[i].Windows; live[i].Name = model[i].Name; live[i].Pinned = model[i].Pinned; }
            CheckBounces();
            return;
        }
        Rebuild(model, force || resized);
        if (resized) { LayoutWindow(); ComputeTargets(); SnapSizes(); }
        CheckBounces();
    }

    void Rebuild(List<Tile> model, bool refreshIcons)
    {
        // apps opening grow in and apps quitting shrink away (only for live changes, not settings reloads)
        bool animate = !refreshIcons && _tiles.Count > 0 && !_hidden && !_suppressed;
        var oldOrder = _tiles.ToList();
        var old = _tiles.Where(t => !t.Removing).ToDictionary(t => t.Key);
        var leaving = oldOrder.Where(t => t.Removing || !model.Any(m => m.Key == t.Key)).ToList();
        if (!animate)
            foreach (var t in leaving) RemoveVisuals(t);
        _tiles.Clear();
        foreach (var m in model)
        {
            if (old.TryGetValue(m.Key, out var existing) && existing.Kind == m.Kind)
            {
                existing.Windows = m.Windows; existing.Name = m.Name; existing.Pinned = m.Pinned;
                existing.Dot.Opacity = m.Windows.Count > 0 ? 1 : 0;
                if (refreshIcons)
                {
                    if (existing.Kind == "sep") existing.Line!.Height = Base * 0.8;
                    else existing.Img.Source = IconFor(existing);
                }
                _tiles.Add(existing);
                continue;
            }
            if (existing != null)
            {
                _canvas.Children.Remove(existing.Img); _canvas.Children.Remove(existing.Dot);
                if (existing.Line != null) _canvas.Children.Remove(existing.Line);
            }
            m.Target = Base;
            m.Size = animate ? 0 : Base;
            BuildTile(m);
            _tiles.Add(m);
        }
        if (animate)
        {
            foreach (var t in leaving)
            {
                t.Removing = true; t.Pinned = null; t.Windows = new List<AppWindow>();
                t.Key = "gone:" + Guid.NewGuid().ToString("N");
                t.Dot.Opacity = 0;
                _tiles.Insert(Math.Min(oldOrder.IndexOf(t), _tiles.Count), t);
            }
        }
        LayoutWindow();
        if (refreshIcons || !animate) _mouseX = double.NaN;
        ComputeTargets();
        if (animate) { Place(); StartAnimating(); } else SnapSizes();
    }

    void RemoveVisuals(Tile t)
    {
        _canvas.Children.Remove(t.Img); _canvas.Children.Remove(t.Dot);
        if (t.Line != null) _canvas.Children.Remove(t.Line);
    }

    int IconPixels => Base * Mag * _scale > 128 ? 256 : Base * Mag * _scale > 64 ? 128 : 64;

    void BuildTile(Tile t)
    {
        t.Dot = new Ellipse { Width = 4, Height = 4, Opacity = t.Windows.Count > 0 ? 1 : 0, IsHitTestVisible = false };
        t.Dot.SetResourceReference(Shape.FillProperty, "Fg");
        if (t.Kind == "sep")
        {
            t.Line = new Border { Width = 1, Height = Base * 0.8, IsHitTestVisible = false };
            t.Line.SetResourceReference(Border.BackgroundProperty, "Separator");
            t.Img = new Image();
            _canvas.Children.Add(t.Line);
            return;
        }
        var img = new Image { Width = Base, Height = Base, Stretch = Stretch.Uniform, RenderTransform = t.Bounce, Cursor = Cursors.Arrow };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
        t.Img = img;
        img.Source = IconFor(t);
        _canvas.Children.Add(img);
        _canvas.Children.Add(t.Dot);

        img.MouseEnter += (_, _) => { if (!_dragging && !t.Removing) ShowLabel(t); };
        img.MouseLeftButtonDown += (_, e) => Press(t, e);
        img.MouseUp += (_, e) => { if (e.ChangedButton == MouseButton.Middle) LaunchNew(t); };
        img.MouseRightButtonUp += (_, e) => { if (!t.Removing) ShowContextMenu(t); e.Handled = true; };
        if (t.Kind == "trash")
        {
            img.AllowDrop = true;
            img.Drop += (_, e) =>
            {
                if (e.Data.GetData(DataFormats.FileDrop) is string[] files) { RecycleFiles(files); UpdateTrash(t); }
                e.Handled = true;
            };
        }
    }

    ImageSource IconFor(Tile t)
    {
        ImageSource? src = null;
        try
        {
            src = t.Kind switch
            {
                "trash" => TrashIcon(),
                "downloads" => IconLoader.Get(DownloadsPath(), IconPixels),
                "launchpad" => _tablet ? AppLibraryIcon() : LaunchpadIcon(),
                _ => t.Pinned != null
                    ? IconLoader.ForApp(t.Pinned.ExePath, t.Pinned.Aumid, t.Pinned.Launch, IconPixels)
                    : IconLoader.ForApp(t.Windows.FirstOrDefault()?.ExePath, t.Windows.FirstOrDefault()?.Aumid, null, IconPixels),
            };
            if (t.Kind == "app" && S.MacIcons) src = IconStyler.Style(src, IconPixels);
        }
        catch (Exception ex) { Log.Error("dock icon " + t.Name, ex); }
        return src ?? Placeholder(t.Name);
    }

    static ImageSource? _libraryIcon;
    /// <summary>iPad's App Library icon: a frosted square holding four little app squares.</summary>
    static ImageSource AppLibraryIcon()
    {
        if (_libraryIcon != null) return _libraryIcon;
        var g = new DrawingGroup();
        g.Children.Add(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, 64, 64))));
        g.Children.Add(new GeometryDrawing(new SolidColorBrush(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF)), new Pen(new SolidColorBrush(Color.FromArgb(0x50, 0xFF, 0xFF, 0xFF)), 0.6), IconStyler.Squircle(new Rect(5.12, 4.4, 53.76, 53.76))));
        var colors = new[] { (0x0A84FF, 0x64D2FF), (0x30D158, 0x34C759), (0xFF9F0A, 0xFFD60A), (0xFF375F, 0xBF5AF2) };
        for (int i = 0; i < 4; i++)
        {
            var (c1, c2) = colors[i];
            var b = new LinearGradientBrush(Color.FromRgb((byte)(c2 >> 16), (byte)(c2 >> 8), (byte)c2), Color.FromRgb((byte)(c1 >> 16), (byte)(c1 >> 8), (byte)c1), 90);
            g.Children.Add(new GeometryDrawing(b, null, new RectangleGeometry(new Rect(14 + (i % 2) * 19, 13.3 + (i / 2) * 19, 16, 16), 4.5, 4.5)));
        }
        var img = new DrawingImage(g); img.Freeze();
        return _libraryIcon = img;
    }

    static ImageSource? _launchpadIcon;
    /// <summary>Grey rounded square with a 3×3 grid of coloured squares.</summary>
    static ImageSource LaunchpadIcon()
    {
        if (_launchpadIcon != null) return _launchpadIcon;
        var g = new DrawingGroup();
        g.Children.Add(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, 64, 64))));
        var bg = new LinearGradientBrush(Color.FromRgb(0xF4, 0xF4, 0xF6), Color.FromRgb(0xC9, 0xCA, 0xD0), 90);
        g.Children.Add(new GeometryDrawing(bg, new Pen(new SolidColorBrush(Color.FromArgb(0x30, 0, 0, 0)), 0.6), IconStyler.Squircle(new Rect(5.12, 4.4, 53.76, 53.76))));
        var colors = new[] { 0xFF5F57, 0xFEBC2E, 0x28C840, 0x0A84FF, 0xBF5AF2, 0xFF375F, 0x64D2FF, 0xFF9F0A, 0x30D158 };
        for (int i = 0; i < 9; i++)
        {
            int c = colors[i];
            var b = new SolidColorBrush(Color.FromRgb((byte)(c >> 16), (byte)(c >> 8), (byte)c));
            g.Children.Add(new GeometryDrawing(b, null, new RectangleGeometry(new Rect(15 + (i % 3) * 12.5, 15 + (i / 3) * 12.5, 9, 9), 2.5, 2.5)));
        }
        var img = new DrawingImage(g); img.Freeze();
        return _launchpadIcon = img;
    }

    /// <summary>Rounded square with the app's initial, so a tile is never an invisible, unclickable gap.</summary>
    static ImageSource Placeholder(string name)
    {
        string letter = string.IsNullOrWhiteSpace(name) ? "?" : name.Trim()[..1].ToUpperInvariant();
        var g = new DrawingGroup();
        var bg = new LinearGradientBrush(Color.FromRgb(0x8E, 0x8E, 0x93), Color.FromRgb(0x63, 0x63, 0x66), 90);
        g.Children.Add(new GeometryDrawing(bg, null, IconStyler.Squircle(new Rect(5.12, 4.4, 53.76, 53.76))));
        var text = new FormattedText(letter, System.Globalization.CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal), 30, Brushes.White, 1.0);
        g.Children.Add(new GeometryDrawing(Brushes.White, null, text.BuildGeometry(new Point(32 - text.Width / 2, 32 - text.Height / 2))));
        g.Children.Add(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, 64, 64))));
        var img = new DrawingImage(g); img.Freeze();
        return img;
    }

    // ------------------------------------------------------------------ geometry
    /// <summary>Size the window to the Dock (+ room for magnification and labels) and centre it at the bottom.</summary>
    void LayoutWindow()
    {
        double baseTotal = _tiles.Sum(t => t.Width(Base));
        double growth = Base * (Mag - 1) * 3.2;
        double screenW = _screen.Width / _scale, screenH = _screen.Height / _scale;
        _winW = Math.Min(screenW, baseTotal + PadX * 2 + growth + 40);
        _winH = BgHeight + Gap + Base * (Mag - 1) + LabelRoom;
        _win.Width = _winW; _win.Height = _winH;
        _left = double.NaN; // new width: start centred
        _win.Left = _screen.Left / _scale + (screenW - _winW) / 2;
        _win.Top = _screen.Top / _scale + screenH - _winH;
        if (_hidden) _slide.Y = _winH;
    }

    void ComputeTargets()
    {
        double b = Base, mag = Mag;
        double total = _tiles.Sum(t => t.Width(b));
        double x = (_winW - total) / 2, reach = b * 2.8;
        foreach (var t in _tiles)
        {
            double w = t.Width(b), center = x + w / 2;
            x += w;
            if (t.Removing) { t.Target = 0; continue; }
            if (t.Kind == "sep" || double.IsNaN(_mouseX) || mag <= 1.01 || _dragging) { t.Target = b; continue; }
            double d = Math.Abs(_mouseX - center) / reach;
            t.Target = d < 1 ? b * (1 + (mag - 1) * (Math.Cos(d * Math.PI) + 1) / 2) : b;
        }
    }

    void SnapSizes()
    {
        foreach (var t in _tiles) t.Size = t.Target;
        Place();
    }

    /// <summary>Position every element from the current sizes. Pure Canvas coordinates: no layout pass.</summary>
    double _left = double.NaN;

    /// <summary>Where the Dock's first tile starts. While the pointer is over the Dock the layout is anchored at the
    /// pointer, so the icon under it stays under it as its neighbours grow (as on macOS); otherwise it eases back to centre.</summary>
    double DockLeft(double total)
    {
        double centred = (_winW - total) / 2;
        double min = PadX, max = Math.Max(min, _winW - total - PadX);
        if (double.IsNaN(_mouseX) || _dragging || _tiles.Count == 0)
        {
            if (double.IsNaN(_left) || Math.Abs(_left - centred) < 0.5) return _left = centred;
            _left += (centred - _left) * 0.4;
            return _left;
        }
        // which tile is the pointer over in the resting (unmagnified) layout, and how far across it?
        double restTotal = _tiles.Sum(t => t.Width(t.Removing ? 0 : Base));
        double rx = (_winW - restTotal) / 2, frac = 0; int j = 0;
        for (int i = 0; i < _tiles.Count; i++)
        {
            double w = _tiles[i].Width(_tiles[i].Removing ? 0 : Base);
            j = i;
            if (_mouseX < rx + w || i == _tiles.Count - 1) { frac = w > 0 ? Math.Clamp((_mouseX - rx) / w, 0, 1) : 0; break; }
            rx += w;
        }
        double before = 0;
        for (int i = 0; i < j; i++) before += _tiles[i].Width(_tiles[i].Size);
        double anchored = _mouseX - (before + frac * _tiles[j].Width(_tiles[j].Size));
        return _left = Math.Clamp(anchored, min, max);
    }

    void Place()
    {
        double total = _tiles.Sum(t => t.Width(t.Size));
        double left = DockLeft(total);
        double bottom = _winH - Gap;                // bottom edge of the Dock background
        double iconBottom = bottom - DotArea;

        Canvas.SetLeft(_bg, left - PadX); Canvas.SetTop(_bg, bottom - BgHeight);
        _bg.Width = total + PadX * 2; _bg.Height = BgHeight;

        bool hovering = !double.IsNaN(_mouseX);
        double hitTop = hovering ? iconBottom - Base * Mag - 4 : bottom - BgHeight;
        Canvas.SetLeft(_hitArea, left - PadX); Canvas.SetTop(_hitArea, hitTop);
        _hitArea.Width = total + PadX * 2; _hitArea.Height = bottom - hitTop;

        double x = left;
        foreach (var t in _tiles)
        {
            double w = t.Width(t.Size);
            double cx = x + w / 2;
            t.X = cx;
            if (t.Kind == "sep")
            {
                Canvas.SetLeft(t.Line!, cx - 0.5); Canvas.SetTop(t.Line!, iconBottom - Base * 0.8 - Base * 0.06);
            }
            else
            {
                t.Img.Width = t.Img.Height = t.Size;
                Canvas.SetLeft(t.Img, cx - t.Size / 2); Canvas.SetTop(t.Img, iconBottom - t.Size);
                Canvas.SetLeft(t.Dot, cx - 2); Canvas.SetTop(t.Dot, bottom - DotArea / 2 - 1);
                t.Dot.Visibility = _tablet ? Visibility.Hidden : Visibility.Visible; // iPad: no running dots
            }
            x += w;
        }
        if (_label.Visibility == Visibility.Visible && _labelTile != null) PositionLabel(_labelTile);
    }

    // ------------------------------------------------------------------ magnification animation
    void StartAnimating()
    {
        ComputeTargets();
        if (_animating) return;
        _animating = true;
        _lastFrame = TimeSpan.Zero;
        CompositionTarget.Rendering += OnFrame;
    }

    void OnFrame(object? sender, EventArgs e)
    {
        // cap at ~60 fps even on 120/144 Hz screens: every frame re-uploads the window bitmap
        var now = ((RenderingEventArgs)e).RenderingTime;
        if (now - _lastFrame < TimeSpan.FromMilliseconds(15)) return;
        _lastFrame = now;
        bool moving = false;
        foreach (var t in _tiles)
        {
            double diff = t.Target - t.Size;
            if (Math.Abs(diff) < 0.25) t.Size = t.Target; else { t.Size += diff * 0.4; moving = true; }
        }
        Place();
        if (!double.IsNaN(_left) && Math.Abs(_left - (_winW - _tiles.Sum(t => t.Width(t.Size))) / 2) >= 0.5 && double.IsNaN(_mouseX)) moving = true;
        if (_tiles.Any(t => t.Removing && t.Size < 0.5))
        {
            foreach (var t in _tiles.Where(t => t.Removing && t.Size < 0.5).ToList()) { RemoveVisuals(t); _tiles.Remove(t); }
            _relayout = true;
            Place();
        }
        if (!moving)
        {
            CompositionTarget.Rendering -= OnFrame; _animating = false;
            if (_relayout) { _relayout = false; LayoutWindow(); ComputeTargets(); SnapSizes(); }
        }
    }

    Tile? _labelTile;
    bool _relayout;

    void ShowLabel(Tile t)
    {
        if (t.Kind == "sep" || _tablet) return;
        _labelTile = t;
        _labelText.Text = t.Name;
        _label.Visibility = Visibility.Visible;
        PositionLabel(t);
    }

    void PositionLabel(Tile t)
    {
        _label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = _label.DesiredSize;
        double iconTop = _winH - Gap - DotArea - t.Size;
        Canvas.SetLeft(_label, Math.Clamp(t.X - size.Width / 2, 0, Math.Max(0, _winW - size.Width)));
        Canvas.SetTop(_label, Math.Max(0, iconTop - size.Height - 8));
    }

    // ------------------------------------------------------------------ actions
    void Click(Tile t)
    {
        _label.Visibility = Visibility.Hidden;
        switch (t.Kind)
        {
            case "trash": AppCatalog.Launch("explorer.exe", "shell:RecycleBinFolder"); return;
            case "downloads": AppCatalog.Open(DownloadsPath()); return;
            case "launchpad": Shell.Current?.ToggleLaunchpad(); return;
        }
        var live = t.Windows.Where(w => Native.IsWindow(w.Hwnd)).ToList();
        if (live.Count == 0)
        {
            if (t.Pinned != null) { BounceTile(t); AppCatalog.Launch(t.Pinned.Launch); }
            return;
        }
        // like macOS: bring the app forward; if every window is minimised, restore them all
        if (live.All(w => Native.IsIconic(w.Hwnd)))
        {
            foreach (var w in live.AsEnumerable().Reverse().Skip(1)) Native.ShowWindowAsync(w.Hwnd, Native.SW_RESTORE);
            WindowTracker.Activate(live[0].Hwnd);
            return;
        }
        var target = live.FirstOrDefault(w => !Native.IsIconic(w.Hwnd)) ?? live[0];
        WindowTracker.Activate(target.Hwnd);
    }

    void LaunchNew(Tile t)
    {
        var first = t.Windows.FirstOrDefault();
        string? target = t.Pinned?.Launch
            ?? (first != null && first.IsStoreApp && !string.IsNullOrEmpty(first.Aumid) ? @"shell:AppsFolder\" + first.Aumid : first?.ExePath);
        if (string.IsNullOrEmpty(target)) return;
        BounceTile(t);
        AppCatalog.Launch(target);
    }

    /// <summary>macOS: the icon keeps bouncing until the app's window shows up (or 10 s pass).</summary>
    void BounceTile(Tile t)
    {
        t.BounceStart = DateTime.Now;
        t.BounceBaseCount = t.Windows.Count;
        var anim = new DoubleAnimation(0, -Base * 0.45, TimeSpan.FromMilliseconds(260))
        { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } };
        Timeline.SetDesiredFrameRate(anim, 60);
        t.Bounce.BeginAnimation(TranslateTransform.YProperty, anim);
        _bounceCheck.Start();
    }

    void CheckBounces()
    {
        bool any = false;
        foreach (var t in _tiles)
        {
            if (t.BounceStart == DateTime.MinValue) continue;
            bool opened = t.Windows.Count > t.BounceBaseCount;
            if (opened || (DateTime.Now - t.BounceStart).TotalSeconds > 10 || t.Removing)
            {
                t.BounceStart = DateTime.MinValue;
                var settle = new DoubleAnimation(0, TimeSpan.FromMilliseconds(160)) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn } };
                t.Bounce.BeginAnimation(TranslateTransform.YProperty, settle);
            }
            else any = true;
        }
        if (!any) _bounceCheck.Stop();
    }

    /// <summary>An app was launched from Launchpad or Spotlight: bounce its Dock icon if it's pinned.</summary>
    public void BounceFor(string? launch, string? exe, string? aumid)
    {
        var t = _tiles.FirstOrDefault(x => x.Pinned != null && !x.Removing && (
            (!string.IsNullOrEmpty(launch) && launch.Equals(x.Pinned.Launch, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrEmpty(exe) && exe.Equals(x.Pinned.ExePath, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrEmpty(aumid) && aumid.Equals(x.Pinned.Aumid, StringComparison.OrdinalIgnoreCase))));
        if (t != null && !_hidden && !_suppressed) BounceTile(t);
    }

    void ShowContextMenu(Tile t)
    {
        _label.Visibility = Visibility.Hidden;
        var items = new List<object>();
        if (t.Kind == "launchpad")
        {
            items.Add(Ui.Item("Open", () => Click(t)));
            items.Add(Ui.Sep());
            items.Add(Ui.Item("Remove from Dock", () => { S.DockShowLaunchpad = false; Settings.Commit(); }));
        }
        else if (t.Kind == "trash")
        {
            items.Add(Ui.Item("Open", () => Click(t)));
            items.Add(Ui.Sep());
            items.Add(Ui.Item("Empty Recycle Bin", () => { Native.SHEmptyRecycleBin(IntPtr.Zero, null, 0); UpdateTrash(t); }, _trashCount != 0));
        }
        else if (t.Kind == "downloads")
        {
            items.Add(Ui.Item("Open", () => Click(t)));
            var recent = RecentDownloads(8);
            if (recent.Count > 0) items.Add(Ui.Sep());
            foreach (var f in recent) items.Add(Ui.Item(System.IO.Path.GetFileName(f), () => AppCatalog.Open(f)));
        }
        else
        {
            var live = t.Windows.Where(w => Native.IsWindow(w.Hwnd)).ToList();
            foreach (var w in live)
            {
                string title = Native.GetText(w.Hwnd);
                if (title.Length > 50) title = title[..50] + "…";
                items.Add(Ui.Item(title, () => WindowTracker.Activate(w.Hwnd), isChecked: w.Hwnd == WindowTracker.LastExternalForeground));
            }
            if (live.Count > 0) items.Add(Ui.Sep());
            items.Add(Ui.Item("New Window", () => LaunchNew(t)));
            items.Add(Ui.Item("Keep in Dock", () => TogglePin(t), isChecked: t.Pinned != null));
            string? path = t.Pinned?.ExePath ?? live.FirstOrDefault()?.ExePath;
            if (!string.IsNullOrEmpty(path) && File.Exists(path)) items.Add(Ui.Item("Show in File Explorer", () => AppCatalog.Reveal(path)));
            if (live.Count > 0)
            {
                items.Add(Ui.Sep());
                items.Add(Ui.Item("Hide", () => { foreach (var w in live) WindowTracker.Minimize(w.Hwnd); }));
                items.Add(Ui.Item("Quit", () => { foreach (var w in live) WindowTracker.Close(w.Hwnd); }));
            }
        }
        var menu = Ui.Menu(items);
        _menuOpen = true;
        menu.Closed += (_, _) => { _menuOpen = false; _mouseX = double.NaN; StartAnimating(); };
        Ui.ShowMenu(menu, t.Img, PlacementMode.Top, -10, -4);
    }

    void ShowDockMenu()
    {
        _label.Visibility = Visibility.Hidden;
        var items = new List<object>
        {
            Ui.Item("Turn Magnification " + (S.DockMagnify ? "Off" : "On"), () => { S.DockMagnify = !S.DockMagnify; Settings.Commit(); }),
            Ui.Item("Automatically Hide", () => { S.DockMode = S.DockMode == "AutoHide" ? "Smart" : "AutoHide"; Settings.Commit(); }, isChecked: S.DockMode == "AutoHide"),
            Ui.Sep(),
            Ui.Item("Dock Settings…", () => Shell.Current?.OpenSettings()),
        };
        var menu = Ui.Menu(items);
        _menuOpen = true;
        menu.Closed += (_, _) => { _menuOpen = false; _mouseX = double.NaN; StartAnimating(); };
        Ui.ShowMenu(menu, _bg, PlacementMode.MousePoint, 0, 0);
    }

    void TogglePin(Tile t)
    {
        var pins = S.Pinned ??= new List<DockItem>();
        if (t.Pinned != null) pins.Remove(t.Pinned);
        else
        {
            var w = t.Windows.FirstOrDefault();
            if (w == null) return;
            pins.Add(w.IsStoreApp && !string.IsNullOrEmpty(w.Aumid)
                ? new DockItem { Name = t.Name, Launch = @"shell:AppsFolder\" + w.Aumid, Aumid = w.Aumid }
                : new DockItem { Name = t.Name, Launch = w.ExePath, ExePath = w.ExePath, Aumid = w.Aumid });
        }
        Settings.Commit();
    }

    // ------------------------------------------------------------------ drag to reorder / remove
    void DragMove(Point p)
    {
        if (_pressTile?.Pinned == null) return;
        if (!_dragging)
        {
            if ((p - _pressPoint).Length < 8) return;
            _dragging = true;
            _label.Visibility = Visibility.Hidden;
            _mouseX = double.NaN;
            ComputeTargets(); SnapSizes();
            Mouse.Capture(_canvas);
        }
        bool out_ = _pressPoint.Y - p.Y > Base * 1.5; // dragged far up → leaves the Dock
        _pressTile.Img.Opacity = out_ ? (_tablet ? 0 : 0.3) : 0.75;
        if (_tablet)
        {
            // tablet: the icon lifts out of the Dock and follows the finger onto the home screen
            if (out_) { _ghost ??= new DragGhost(_pressTile.Img.Source, Base * 1.15); _ghost.MoveTo(ToScreen(p)); return; }
            _ghost?.Close(); _ghost = null;
        }
        var pins = S.Pinned!;
        int from = pins.IndexOf(_pressTile.Pinned);
        int to = InsertIndex(p.X);
        if (to != from && to >= 0 && from >= 0)
        {
            pins.RemoveAt(from);
            pins.Insert(Math.Min(to, pins.Count), _pressTile.Pinned);
            // the pinned tiles keep their slots in the Dock; refill those slots in the new pin order
            var slots = Enumerable.Range(0, _tiles.Count).Where(i => _tiles[i].Pinned != null && _tiles[i].Key.StartsWith("pin:")).ToList();
            var byPin = _tiles.Where(t => t.Pinned != null && t.Key.StartsWith("pin:")).ToList();
            var ordered = pins.Select(pin => byPin.FirstOrDefault(t => t.Pinned == pin)).Where(t => t != null).ToList();
            for (int j = 0; j < slots.Count && j < ordered.Count; j++) _tiles[slots[j]] = ordered[j]!;
            Place();
        }
    }

    /// <summary>Which pin position the pointer is over (index into S.Pinned).</summary>
    int InsertIndex(double x)
    {
        double total = _tiles.Sum(t => t.Width(Base));
        double left = (_winW - total) / 2;
        int k = -1;
        foreach (var t in _tiles)
        {
            double w = t.Width(Base);
            if (t.Pinned != null && t.Key.StartsWith("pin:"))
            {
                k++;
                if (x < left + w) return k;
            }
            left += w;
        }
        return k;
    }

    bool _releasing;
    DragGhost? _ghost;

    Point ToScreen(Point canvas)
    {
        var w = _canvas.TranslatePoint(canvas, _win);
        return new Point(_win.Left + w.X, _win.Top + w.Y);
    }

    void OnRelease(Point p)
    {
        var t = _pressTile;
        if (t == null) return;
        _releasing = true;
        try { Mouse.Capture(null); } finally { _releasing = false; }
        _pressTile = null;
        if (_dragging)
        {
            _dragging = false;
            t.Img.Opacity = 1;
            _ghost?.Close(); _ghost = null;
            if (_pressPoint.Y - p.Y > Base * 1.5 && t.Pinned != null)
            {
                S.Pinned!.Remove(t.Pinned);
                if (_tablet) Shell.Current?.PlaceOnHome(t.Pinned, ToScreen(p)); // dropped on the home screen: put it where the finger let go
            }
            Settings.Commit();
            return;
        }
        if (TileAt(p) == t) Click(t);
    }

    void CancelPress()
    {
        var t = _pressTile;
        _pressTile = null;
        if (Mouse.Captured == _canvas) { _releasing = true; try { Mouse.Capture(null); } finally { _releasing = false; } }
        _ghost?.Close(); _ghost = null;
        if (_dragging && t != null)
        {
            _dragging = false;
            t.Img.Opacity = 1;
            Settings.Commit(); // keep whatever order was reached
        }
    }

    Tile? TileAt(Point p) =>
        (VisualTreeHelper.HitTest(_canvas, p)?.VisualHit is Image im ? _tiles.FirstOrDefault(x => x.Img == im && x.Kind != "sep" && !x.Removing) : null)
        ?? ColumnTile(p);

    /// <summary>Like macOS, the whole column of the Dock belongs to an icon, gaps included: no dead spots between icons.</summary>
    Tile? ColumnTile(Point p)
    {
        if (p.Y < Canvas.GetTop(_hitArea) || p.Y > _winH - Gap) return null;
        foreach (var t in _tiles)
        {
            if (t.Kind == "sep" || t.Removing) continue;
            double half = t.Width(t.Size) / 2;
            if (p.X >= t.X - half && p.X < t.X + half) return t;
        }
        return null;
    }

    void Press(Tile t, MouseButtonEventArgs e)
    {
        _pressTile = t; _pressPoint = e.GetPosition(_canvas);
        Mouse.Capture(_canvas); // every release comes back to us, even outside the Dock
        e.Handled = true;
    }

    /// <summary>Is this screen point (DIPs) on the Dock? Used for dragging an app from the home screen into it.</summary>
    public bool Contains(Point screen) =>
        _win.IsVisible && !_hidden && screen.X >= _win.Left && screen.X <= _win.Left + _winW && screen.Y >= _win.Top + Canvas.GetTop(_hitArea) - 24;

    /// <summary>Add an app to the Dock where it was dropped (between the icons under that x).</summary>
    public void PinAt(DockItem item, double screenX)
    {
        var pins = S.Pinned ??= new List<DockItem>();
        if (pins.Any(p => p.Launch.Equals(item.Launch, StringComparison.OrdinalIgnoreCase))) return;
        int idx = 0;
        foreach (var t in _tiles)
            if (t.Pinned != null && !t.Removing && _win.Left + t.X < screenX) idx = pins.IndexOf(t.Pinned) + 1;
        pins.Insert(Math.Clamp(idx, 0, pins.Count), item);
        Settings.Commit();
    }

    void OnDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
        var pins = S.Pinned ??= new List<DockItem>();
        foreach (var f in files)
        {
            string ext = System.IO.Path.GetExtension(f).ToLowerInvariant();
            if (ext is not (".exe" or ".lnk" or ".appref-ms")) continue;
            if (pins.Any(p => p.Launch.Equals(f, StringComparison.OrdinalIgnoreCase))) continue;
            pins.Add(new DockItem { Name = System.IO.Path.GetFileNameWithoutExtension(f), Launch = f, ExePath = ext == ".exe" ? f : ResolveShortcut(f) });
        }
        Settings.Commit();
    }

    static string? ResolveShortcut(string lnk)
    {
        try
        {
            var t = Type.GetTypeFromProgID("WScript.Shell");
            if (t == null) return null;
            dynamic sh = Activator.CreateInstance(t)!;
            dynamic sc = sh.CreateShortcut(lnk);
            string target = sc.TargetPath;
            return File.Exists(target) ? target : null;
        }
        catch { return null; }
    }

    // ------------------------------------------------------------------ trash & downloads
    ImageSource? TrashIcon(bool force = false)
    {
        if (force) IconLoader.Invalidate(TrashId);
        return IconLoader.Get(TrashId, IconPixels);
    }

    void UpdateTrash(Tile t)
    {
        var info = new Native.SHQUERYRBINFO { cbSize = Marshal.SizeOf<Native.SHQUERYRBINFO>() };
        long count = Native.SHQueryRecycleBin(null, ref info) == 0 ? info.i64NumItems : 0;
        bool changed = _trashCount >= 0 && (count == 0) != (_trashCount == 0);
        _trashCount = count;
        if (changed) t.Img.Source = TrashIcon(force: true);
    }

    static string DownloadsPath()
    {
        string p = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        return Directory.Exists(p) ? p : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    static List<string> RecentDownloads(int n)
    {
        try
        {
            return new DirectoryInfo(DownloadsPath()).EnumerateFileSystemInfos()
                .Where(f => !f.Name.StartsWith(".") && !f.Name.EndsWith(".tmp") && !f.Name.EndsWith(".crdownload") && !f.Name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => f.LastWriteTime).Take(n).Select(f => f.FullName).ToList();
        }
        catch { return new List<string>(); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd; public uint wFunc; public string pFrom; public string? pTo; public ushort fFlags;
        public bool fAnyOperationsAborted; public IntPtr hNameMappings; public string? lpszProgressTitle;
    }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHFileOperation(ref SHFILEOPSTRUCT op);

    static void RecycleFiles(string[] files)
    {
        var op = new SHFILEOPSTRUCT { wFunc = 3, pFrom = string.Join("\0", files) + "\0\0", fFlags = 0x40 | 0x10 };
        SHFileOperation(ref op);
    }
}
