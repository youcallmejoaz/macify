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
    const double PadX = 6, PadTop = 5, DotArea = 9, Gap = 5, Spacing = 5, SepWidth = 13, LabelRoom = 40, Radius = 17;
    const string TrashId = "::{645FF040-5081-101B-9F08-00AA002F954E}";

    readonly Window _win;
    readonly Canvas _canvas;
    readonly Border _bg;
    readonly Rectangle _hitArea;
    readonly Border _label;
    readonly TextBlock _labelText;
    readonly TranslateTransform _slide = new();
    readonly DispatcherTimer _refreshDebounce, _safetyRefresh, _modeTimer;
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
    double Base => S.DockIconSize;
    double Mag => S.DockMagnify ? S.DockMagnification : 1.0;
    double BgHeight => PadTop + Base + DotArea;
    string Mode => S.DockMode;

    sealed class Tile
    {
        public string Kind = "app";       // app | sep | trash | downloads
        public string Key = "";
        public string Name = "";
        public DockItem? Pinned;
        public List<AppWindow> Windows = new();
        public Image Img = null!;
        public Ellipse Dot = null!;
        public Border? Line;
        public TranslateTransform Bounce = new();
        public double Size, Target, X;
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
            if (_pressTile != null) { DragMove(e.GetPosition(_canvas)); return; }
            _mouseX = e.GetPosition(_canvas).X;
            StartAnimating();
        };
        _canvas.MouseLeave += (_, _) => { if (_dragging) return; _mouseX = double.NaN; _label.Visibility = Visibility.Hidden; StartAnimating(); };
        _canvas.MouseLeftButtonUp += (_, e) => EndDrag(e.GetPosition(_canvas));
        _win.DragOver += (_, e) => { e.Effects = DragDropEffects.Link; e.Handled = true; };
        _win.Drop += OnDrop;

        _refreshDebounce = new DispatcherTimer(TimeSpan.FromMilliseconds(150), DispatcherPriority.Background, (_, _) => { _refreshDebounce!.Stop(); Refresh(false); }, _win.Dispatcher);
        _safetyRefresh = new DispatcherTimer(TimeSpan.FromSeconds(5), DispatcherPriority.ApplicationIdle, (_, _) => Refresh(false), _win.Dispatcher);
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

    public void SetSuppressed(bool suppressed)
    {
        if (_suppressed == suppressed) return;
        _suppressed = suppressed;
        _win.Visibility = suppressed ? Visibility.Hidden : Visibility.Visible;
        if (!suppressed) WinChrome.ToTop(_win);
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
        bool pointerOver = PointerOverDock(out bool atEdge);
        bool wantHidden = Mode == "AutoHide" || FrontWindowOverlaps();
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
        atEdge = inX && p.Y >= _screen.Bottom - 3;
        double top = _screen.Bottom - (double.IsNaN(_mouseX) ? BgHeight + Gap : Base * Mag + DotArea + Gap) * _scale - 6;
        return inX && p.Y >= top && p.Y < _screen.Bottom;
    }

    /// <summary>True when the front app window is maximised or covers the Dock's area.</summary>
    bool FrontWindowOverlaps()
    {
        IntPtr fg = Native.GetForegroundWindow();
        if (fg == IntPtr.Zero || WindowTracker.IsOwn(fg)) fg = WindowTracker.LastExternalForeground;
        if (fg == IntPtr.Zero || Native.IsIconic(fg) || !Native.IsWindowVisible(fg)) return false;
        string cls = Native.GetClass(fg);
        if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd") return false;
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

        var model = new List<Tile>();
        foreach (var pin in pins)
        {
            var ws = windows.Where(w => Matches(pin, w)).ToList();
            foreach (var w in ws) claimed.Add(w.Hwnd);
            model.Add(new Tile { Key = "pin:" + pin.Launch, Name = pin.Name, Pinned = pin, Windows = ws });
        }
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

        bool same = !force && model.Count == _tiles.Count && model.Select(t => t.Key).SequenceEqual(_tiles.Select(t => t.Key));
        if (same)
        {
            for (int i = 0; i < model.Count; i++)
            {
                var t = _tiles[i];
                t.Windows = model[i].Windows;
                t.Name = model[i].Name;
                double o = t.Windows.Count > 0 ? 1 : 0;
                if (t.Dot.Opacity != o) t.Dot.Opacity = o;
                if (t.Kind == "trash") UpdateTrash(t);
            }
            return;
        }
        Rebuild(model);
    }

    void Rebuild(List<Tile> model)
    {
        // keep existing visuals for tiles that survive so icons don't flicker
        var old = _tiles.ToDictionary(t => t.Key);
        foreach (var t in _tiles)
        {
            if (model.Any(m => m.Key == t.Key)) continue;
            _canvas.Children.Remove(t.Img); _canvas.Children.Remove(t.Dot);
            if (t.Line != null) _canvas.Children.Remove(t.Line);
        }
        _tiles.Clear();
        foreach (var m in model)
        {
            if (old.TryGetValue(m.Key, out var existing) && existing.Kind == m.Kind)
            {
                existing.Windows = m.Windows; existing.Name = m.Name; existing.Pinned = m.Pinned;
                existing.Dot.Opacity = m.Windows.Count > 0 ? 1 : 0;
                _tiles.Add(existing);
                continue;
            }
            if (existing != null)
            {
                _canvas.Children.Remove(existing.Img); _canvas.Children.Remove(existing.Dot);
                if (existing.Line != null) _canvas.Children.Remove(existing.Line);
            }
            m.Size = m.Target = Base;
            BuildTile(m);
            _tiles.Add(m);
        }
        LayoutWindow();
        _mouseX = double.NaN;
        ComputeTargets();
        SnapSizes();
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
        img.Source = t.Kind switch
        {
            "trash" => TrashIcon(),
            "downloads" => IconLoader.Get(DownloadsPath(), IconPixels),
            _ => t.Pinned != null
                ? IconLoader.ForApp(t.Pinned.ExePath, t.Pinned.Aumid, t.Pinned.Launch, IconPixels)
                : IconLoader.ForApp(t.Windows.FirstOrDefault()?.ExePath, t.Windows.FirstOrDefault()?.Aumid, null, IconPixels),
        };
        t.Img = img;
        _canvas.Children.Add(img);
        _canvas.Children.Add(t.Dot);

        img.MouseEnter += (_, _) => { if (!_dragging) ShowLabel(t); };
        img.MouseLeftButtonDown += (_, e) => { _pressTile = t; _pressPoint = e.GetPosition(_canvas); e.Handled = true; };
        img.MouseLeftButtonUp += (_, e) =>
        {
            if (_dragging) return;
            bool wasPressed = _pressTile == t;
            _pressTile = null;
            if (wasPressed) Click(t);
            e.Handled = true;
        };
        img.MouseUp += (_, e) => { if (e.ChangedButton == MouseButton.Middle) LaunchNew(t); };
        img.MouseRightButtonUp += (_, e) => { ShowContextMenu(t); e.Handled = true; };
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
    void Place()
    {
        double total = _tiles.Sum(t => t.Width(t.Size));
        double left = (_winW - total) / 2;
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
        if (!moving) { CompositionTarget.Rendering -= OnFrame; _animating = false; }
    }

    Tile? _labelTile;

    void ShowLabel(Tile t)
    {
        if (t.Kind == "sep") return;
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
        }
        var live = t.Windows.Where(w => Native.IsWindow(w.Hwnd)).ToList();
        if (live.Count == 0)
        {
            if (t.Pinned != null) { BounceTile(t); AppCatalog.Launch(t.Pinned.Launch); }
            return;
        }
        IntPtr front = WindowTracker.LastExternalForeground;
        bool isFront = live.Any(w => w.Hwnd == front);
        if (isFront && live.All(w => !w.Minimized))
        {
            foreach (var w in live) WindowTracker.Minimize(w.Hwnd); // click the active app again → hide it
            return;
        }
        if (live.All(w => w.Minimized)) foreach (var w in live.AsEnumerable().Reverse()) Native.ShowWindowAsync(w.Hwnd, Native.SW_RESTORE);
        WindowTracker.Activate(live[0].Hwnd);
    }

    void LaunchNew(Tile t)
    {
        string? target = t.Pinned?.Launch ?? t.Windows.FirstOrDefault()?.ExePath;
        if (string.IsNullOrEmpty(target)) return;
        BounceTile(t);
        AppCatalog.Launch(target);
    }

    void BounceTile(Tile t)
    {
        var anim = new DoubleAnimation(0, -Base * 0.5, TimeSpan.FromMilliseconds(250))
        { AutoReverse = true, RepeatBehavior = new RepeatBehavior(3), EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } };
        Timeline.SetDesiredFrameRate(anim, 60);
        t.Bounce.BeginAnimation(TranslateTransform.YProperty, anim);
    }

    void ShowContextMenu(Tile t)
    {
        _label.Visibility = Visibility.Hidden;
        var items = new List<object>();
        if (t.Kind == "trash")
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
        _pressTile.Img.Opacity = _pressPoint.Y - p.Y > Base * 1.5 ? 0.3 : 0.75; // dragged far up → will be removed
        var pins = S.Pinned!;
        int from = pins.IndexOf(_pressTile.Pinned);
        int to = InsertIndex(p.X, pins.Count);
        if (to != from && to >= 0 && from >= 0)
        {
            pins.RemoveAt(from);
            pins.Insert(Math.Min(to, pins.Count), _pressTile.Pinned);
            _tiles.Remove(_pressTile);
            _tiles.Insert(Math.Min(to, _tiles.Count), _pressTile);
            Place();
        }
    }

    int InsertIndex(double x, int pinCount)
    {
        double total = _tiles.Sum(t => t.Width(Base));
        double left = (_winW - total) / 2;
        for (int i = 0; i < pinCount && i < _tiles.Count; i++)
        {
            double w = _tiles[i].Width(Base);
            if (x < left + w) return i;
            left += w;
        }
        return pinCount - 1;
    }

    void EndDrag(Point p)
    {
        if (!_dragging) { _pressTile = null; return; }
        Mouse.Capture(null);
        _dragging = false;
        var t = _pressTile!;
        _pressTile = null;
        t.Img.Opacity = 1;
        if (_pressPoint.Y - p.Y > Base * 1.5 && t.Pinned != null) S.Pinned!.Remove(t.Pinned);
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
