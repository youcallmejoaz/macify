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
/// The Dock: a blurred rounded "shelf" window with a transparent icon window on top of it
/// (separate so magnified icons can rise above the shelf without being clipped by the blur).
/// </summary>
public sealed class DockBar
{
    const double PadX = 6, PadTop = 5, DotArea = 9, Gap = 5, Spacing = 4, SepWidth = 13;
    static readonly string TrashId = "::{645FF040-5081-101B-9F08-00AA002F954E}";

    readonly Window _shelf;
    readonly Window _icons;
    readonly Grid _root;
    readonly StackPanel _stack;
    readonly Popup _label;
    readonly TextBlock _labelText;
    readonly DispatcherTimer _refreshTimer, _autoHideTimer;
    AppBar? _appBar;

    readonly List<Tile> _tiles = new();
    readonly List<string> _runningOrder = new();
    double _mouseX = double.NaN;
    bool _animating, _suppressed, _hiddenByAutoHide;
    DateTime _leftAt = DateTime.MaxValue;
    long _trashCount = -1;

    // drag-reorder state
    Tile? _pressTile;
    Point _pressPoint;
    bool _dragging;

    double Base => Settings.Current.DockIconSize;
    double Mag => Settings.Current.DockMagnify ? Settings.Current.DockMagnification : 1.0;

    sealed class Tile
    {
        public string Kind = "app";       // app | sep | trash | downloads
        public string Key = "";
        public string Name = "";
        public DockItem? Pinned;
        public List<AppWindow> Windows = new();
        public FrameworkElement Root = null!;
        public Image Img = null!;
        public Ellipse Dot = null!;
        public TranslateTransform Bounce = new();
        public double Size, Target;
        public double BaseWidth(double b) => Kind == "sep" ? SepWidth : b + Spacing;
    }

    public DockBar()
    {
        // shelf (blurred background)
        _shelf = new Window { AllowsTransparency = true, Background = Brushes.Transparent, Width = 10, Height = 10, Title = "Macify Dock" };
        WinChrome.MakeShellWindow(_shelf, noActivate: true);
        var shelfBorder = new Border { CornerRadius = new CornerRadius(16), BorderThickness = new Thickness(0.8) };
        shelfBorder.SetResourceReference(Border.BorderBrushProperty, "PanelBorder");
        shelfBorder.SetResourceReference(Border.BackgroundProperty, "PanelTint");
        _shelf.Content = shelfBorder;
        Backdrop.Attach(_shelf, () => Theme.DockGradient, 16);

        // icons (transparent, click-through except over the dock)
        _icons = new Window { AllowsTransparency = true, Background = Brushes.Transparent, Title = "Macify Dock Icons", AllowDrop = true };
        WinChrome.MakeShellWindow(_icons, noActivate: true);
        _stack = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom,
            Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)), Margin = new Thickness(0, 0, 0, Gap),
        };
        _root = new Grid();
        _root.Children.Add(_stack);
        _icons.Content = _root;

        _labelText = Ui.Text("", 13);
        var labelBorder = new Border { Child = _labelText, CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 3, 10, 4), BorderThickness = new Thickness(0.5) };
        labelBorder.SetResourceReference(Border.BackgroundProperty, "MenuBg");
        labelBorder.SetResourceReference(Border.BorderBrushProperty, "PanelBorder");
        _label = new Popup { Child = labelBorder, AllowsTransparency = true, Placement = PlacementMode.Top, PopupAnimation = PopupAnimation.None, IsHitTestVisible = false };

        _stack.MouseMove += OnMouseMove;
        _stack.MouseLeave += (_, _) => { _mouseX = double.NaN; _label.IsOpen = false; StartAnimating(); };
        _icons.DragOver += (_, e) => { e.Effects = DragDropEffects.Link; e.Handled = true; };
        _icons.Drop += OnDrop;
        _icons.MouseLeftButtonUp += (_, e) => EndDrag(e.GetPosition(_root));
        _icons.MouseMove += (_, e) => { if (_pressTile != null) DragMove(e.GetPosition(_root)); };

        _refreshTimer = new DispatcherTimer(TimeSpan.FromSeconds(1.2), DispatcherPriority.Background, (_, _) => Refresh(), _icons.Dispatcher);
        _autoHideTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(80), DispatcherPriority.Background, (_, _) => AutoHideTick(), _icons.Dispatcher);
        Theme.Changed += () => { foreach (var t in _tiles) if (t.Kind == "trash") t.Img.Source = TrashIcon(force: true); };
    }

    // ------------------------------------------------------------------ lifecycle
    public void Show()
    {
        if (Settings.Current.Pinned == null) Settings.Current.Pinned = DefaultPins();
        _shelf.Show();
        _icons.Owner = _shelf; // owned window always stays above its owner
        _icons.Show();
        LayoutWindows();
        Refresh(force: true);
        _refreshTimer.Start();
        ApplyReservation();
        _autoHideTimer.Start();
    }

    public void Hide()
    {
        _refreshTimer.Stop();
        _autoHideTimer.Stop();
        _appBar?.Unregister();
        _icons.Hide();
        _shelf.Hide();
    }

    public void Close()
    {
        Hide();
        _icons.Close();
        _shelf.Close();
    }

    public bool IsVisible => _shelf.IsVisible;

    /// <summary>Called on settings change.</summary>
    public void Reload()
    {
        LayoutWindows();
        Refresh(force: true);
        ApplyReservation();
    }

    /// <summary>Hide while a full-screen app is in front.</summary>
    public void SetSuppressed(bool suppressed)
    {
        if (_suppressed == suppressed) return;
        _suppressed = suppressed;
        UpdateVisibility();
    }

    void UpdateVisibility()
    {
        var vis = _suppressed || _hiddenByAutoHide ? Visibility.Hidden : Visibility.Visible;
        if (_shelf.Visibility != vis) { _shelf.Visibility = vis; _icons.Visibility = vis; }
        if (vis == Visibility.Visible) { WinChrome.ToTop(_shelf); WinChrome.ToTop(_icons); }
    }

    void ApplyReservation()
    {
        var (_, _, scale) = Native.PrimaryMonitor();
        if (Settings.Current.DockAutoHide)
        {
            _appBar?.Unregister();
            return;
        }
        _hiddenByAutoHide = false;
        UpdateVisibility();
        _appBar ??= new AppBar(_shelf, Native.ABE_BOTTOM);
        _appBar.Register((int)Math.Ceiling((PadTop + Base + DotArea + Gap) * scale));
        LayoutWindows();
    }

    void AutoHideTick()
    {
        if (!Settings.Current.DockAutoHide) { if (_hiddenByAutoHide) { _hiddenByAutoHide = false; UpdateVisibility(); } return; }
        if (!Native.GetCursorPos(out var p)) return;
        var (b, _, scale) = Native.PrimaryMonitor();
        double shelfTopPx = b.Bottom - (PadTop + Base + DotArea + Gap) * scale;
        double magTopPx = b.Bottom - (Base * Mag + DotArea + Gap + 10) * scale;
        double halfW = (_stack.ActualWidth / 2 + PadX + 20) * scale;
        double cx = (b.Left + b.Right) / 2.0;
        bool inX = p.X >= cx - halfW && p.X <= cx + halfW;
        if (_hiddenByAutoHide)
        {
            if (inX && p.Y >= b.Bottom - 2 && (Native.GetAsyncKeyState(0x01) & 0x8000) == 0)
            {
                _hiddenByAutoHide = false; _leftAt = DateTime.MaxValue; UpdateVisibility();
            }
        }
        else
        {
            bool over = inX && p.Y >= (double.IsNaN(_mouseX) ? shelfTopPx : magTopPx) - 4;
            bool menuOpen = _icons.ContextMenu?.IsOpen == true || _menuOpen;
            if (over || menuOpen || _dragging) _leftAt = DateTime.MaxValue;
            else if (_leftAt == DateTime.MaxValue) _leftAt = DateTime.Now;
            else if ((DateTime.Now - _leftAt).TotalMilliseconds > 450) { _hiddenByAutoHide = true; _label.IsOpen = false; UpdateVisibility(); }
        }
    }

    bool _menuOpen;

    // ------------------------------------------------------------------ geometry
    void LayoutWindows()
    {
        var (b, _, scale) = Native.PrimaryMonitor();
        double screenW = b.Width / scale, screenH = b.Height / scale, left = b.Left / scale, top = b.Top / scale;
        double h = Base * Math.Max(Mag, 1) + DotArea + Gap + 46; // headroom for magnification + label
        _icons.Left = left; _icons.Width = screenW;
        _icons.Top = top + screenH - h; _icons.Height = h;
        UpdateShelf();
    }

    void UpdateShelf()
    {
        var (b, _, scale) = Native.PrimaryMonitor();
        double screenW = b.Width / scale, screenH = b.Height / scale, left = b.Left / scale, top = b.Top / scale;
        double w = Math.Max(_stack.ActualWidth, 40) + PadX * 2;
        double h = PadTop + Base + DotArea;
        double x = left + (screenW - w) / 2, y = top + screenH - Gap - h;
        if (Math.Abs(_shelf.Left - x) > 0.4) _shelf.Left = x;
        if (Math.Abs(_shelf.Top - y) > 0.4) _shelf.Top = y;
        if (Math.Abs(_shelf.Width - w) > 0.4) _shelf.Width = w;
        if (Math.Abs(_shelf.Height - h) > 0.4) _shelf.Height = h;
    }

    // ------------------------------------------------------------------ data
    static List<DockItem> DefaultPins()
    {
        var list = new List<DockItem>();
        string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        list.Add(new DockItem { Name = "File Explorer", Launch = System.IO.Path.Combine(win, "explorer.exe"), ExePath = System.IO.Path.Combine(win, "explorer.exe") });
        foreach (var (name, rel) in new[]
        {
            ("Microsoft Edge", @"Microsoft\Edge\Application\msedge.exe"),
            ("Google Chrome", @"Google\Chrome\Application\chrome.exe"),
        })
        {
            foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) })
            {
                string p = System.IO.Path.Combine(root, rel);
                if (File.Exists(p)) { list.Add(new DockItem { Name = name, Launch = p, ExePath = p }); break; }
            }
        }
        list.Add(new DockItem { Name = "Settings", Launch = @"shell:AppsFolder\windows.immersivecontrolpanel_cw5n1h2txyewy!microsoft.windows.immersivecontrolpanel", Aumid = "windows.immersivecontrolpanel_cw5n1h2txyewy!microsoft.windows.immersivecontrolpanel" });
        return list;
    }

    static bool Matches(DockItem pin, AppWindow w)
    {
        if (!string.IsNullOrEmpty(pin.ExePath) && pin.ExePath.Equals(w.ExePath, StringComparison.OrdinalIgnoreCase)) return true;
        if (!string.IsNullOrEmpty(pin.Aumid) && pin.Aumid.Equals(w.Aumid, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public void Refresh() => Refresh(false);

    void Refresh(bool force)
    {
        if (_dragging) return;
        var s = Settings.Current;
        var windows = WindowTracker.GetAppWindows();
        var pins = s.Pinned ?? new List<DockItem>();
        var claimed = new HashSet<IntPtr>();

        var model = new List<Tile>();
        foreach (var pin in pins)
        {
            var ws = windows.Where(w => Matches(pin, w)).ToList();
            foreach (var w in ws) claimed.Add(w.Hwnd);
            model.Add(new Tile { Kind = "app", Key = "pin:" + pin.Launch, Name = pin.Name, Pinned = pin, Windows = ws });
        }
        var groups = windows.Where(w => !claimed.Contains(w.Hwnd)).GroupBy(w => w.GroupKey).ToDictionary(g => g.Key, g => g.ToList());
        _runningOrder.RemoveAll(k => !groups.ContainsKey(k));
        foreach (var k in groups.Keys) if (!_runningOrder.Contains(k)) _runningOrder.Add(k);
        foreach (var k in _runningOrder)
        {
            var ws = groups[k];
            var first = ws[0];
            string name = first.ExePath.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase) || first.ExePath.EndsWith("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase)
                ? (AppCatalog.FindByAumid(first.Aumid ?? "")?.Name ?? first.Title)
                : (AppCatalog.FindByExe(first.ExePath)?.Name ?? WindowTracker.FriendlyName(first.ExePath, first.Title));
            model.Add(new Tile { Kind = "app", Key = "run:" + k, Name = name, Windows = ws });
        }
        if (s.DockShowRecents || s.DockShowTrash) model.Add(new Tile { Kind = "sep", Key = "sep" });
        if (s.DockShowRecents) model.Add(new Tile { Kind = "downloads", Key = "downloads", Name = "Downloads" });
        if (s.DockShowTrash) model.Add(new Tile { Kind = "trash", Key = "trash", Name = "Bin" });

        bool same = !force && model.Count == _tiles.Count && model.Select(t => t.Key).SequenceEqual(_tiles.Select(t => t.Key));
        if (same)
        {
            for (int i = 0; i < model.Count; i++)
            {
                _tiles[i].Windows = model[i].Windows;
                _tiles[i].Dot.Opacity = _tiles[i].Windows.Count > 0 ? 1 : 0;
                if (_tiles[i].Kind == "trash") UpdateTrash(_tiles[i]);
            }
            return;
        }
        Rebuild(model);
    }

    void Rebuild(List<Tile> model)
    {
        _stack.Children.Clear();
        _tiles.Clear();
        foreach (var t in model)
        {
            t.Size = t.Target = Base;
            BuildTile(t);
            _tiles.Add(t);
            _stack.Children.Add(t.Root);
        }
        _stack.UpdateLayout();
        UpdateShelf();
    }

    void BuildTile(Tile t)
    {
        if (t.Kind == "sep")
        {
            var line = new Border { Width = 1, Margin = new Thickness((SepWidth - 1) / 2, 0, (SepWidth - 1) / 2, DotArea - 2), Height = Base * 0.85, VerticalAlignment = VerticalAlignment.Bottom };
            line.SetResourceReference(Border.BackgroundProperty, "Separator");
            t.Root = line;
            t.Img = new Image(); t.Dot = new Ellipse();
            return;
        }
        var img = new Image { Width = Base, Height = Base, Stretch = Stretch.Uniform, RenderTransform = t.Bounce };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
        img.Source = t.Kind switch
        {
            "trash" => TrashIcon(),
            "downloads" => IconLoader.Get(DownloadsPath(), 256),
            _ => t.Pinned != null
                ? IconLoader.ForApp(t.Pinned.ExePath, t.Pinned.Aumid, t.Pinned.Launch)
                : IconLoader.ForApp(t.Windows.FirstOrDefault()?.ExePath, t.Windows.FirstOrDefault()?.Aumid, null),
        };
        var dot = new Ellipse { Width = 4, Height = 4, Margin = new Thickness(0, 2, 0, 3), Opacity = t.Windows.Count > 0 ? 1 : 0 };
        dot.SetResourceReference(Shape.FillProperty, "Fg");
        var sp = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(Spacing / 2, 0, Spacing / 2, 0), Background = Brushes.Transparent };
        sp.Children.Add(img);
        sp.Children.Add(dot);
        t.Root = sp; t.Img = img; t.Dot = dot;

        sp.MouseEnter += (_, _) => { if (!_dragging) ShowLabel(t); };
        sp.MouseLeftButtonDown += (_, e) => { _pressTile = t; _pressPoint = e.GetPosition(_root); e.Handled = true; };
        sp.MouseLeftButtonUp += (_, e) =>
        {
            if (_dragging) return;
            bool wasPressed = _pressTile == t;
            _pressTile = null;
            if (wasPressed) Click(t);
            e.Handled = true;
        };
        sp.MouseUp += (_, e) => { if (e.ChangedButton == MouseButton.Middle) LaunchNew(t); };
        sp.MouseRightButtonUp += (_, e) => { ShowContextMenu(t); e.Handled = true; };
        if (t.Kind == "trash")
        {
            sp.AllowDrop = true;
            sp.Drop += (_, e) =>
            {
                if (e.Data.GetData(DataFormats.FileDrop) is string[] files) { RecycleFiles(files); UpdateTrash(t); }
                e.Handled = true;
            };
        }
    }

    void ShowLabel(Tile t)
    {
        if (t.Kind == "sep") return;
        _labelText.Text = t.Name;
        _label.PlacementTarget = t.Img;
        _label.VerticalOffset = -8;
        _label.HorizontalOffset = 0;
        _label.IsOpen = false;
        _label.IsOpen = true;
        // centre the popup above the icon
        _label.Child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        _label.HorizontalOffset = (t.Img.ActualWidth - _label.Child.DesiredSize.Width) / 2;
    }

    // ------------------------------------------------------------------ magnification
    void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragging) return;
        _mouseX = e.GetPosition(_root).X;
        StartAnimating();
    }

    void StartAnimating()
    {
        ComputeTargets();
        if (_animating) return;
        _animating = true;
        CompositionTarget.Rendering += OnFrame;
    }

    void ComputeTargets()
    {
        double b = Base, mag = Mag;
        double total = _tiles.Sum(t => t.BaseWidth(b));
        double x = (_root.ActualWidth - total) / 2;
        double reach = b * 2.8;
        foreach (var t in _tiles)
        {
            double w = t.BaseWidth(b);
            double center = x + w / 2;
            x += w;
            if (t.Kind == "sep" || double.IsNaN(_mouseX) || mag <= 1.01) { t.Target = b; continue; }
            double d = Math.Abs(_mouseX - center) / reach;
            double f = d < 1 ? (Math.Cos(d * Math.PI) + 1) / 2 : 0;
            t.Target = b * (1 + (mag - 1) * f);
        }
    }

    void OnFrame(object? sender, EventArgs e)
    {
        bool moving = false;
        foreach (var t in _tiles)
        {
            if (t.Kind == "sep") continue;
            double diff = t.Target - t.Size;
            if (Math.Abs(diff) < 0.3) t.Size = t.Target; else { t.Size += diff * 0.38; moving = true; }
            t.Img.Width = t.Img.Height = t.Size;
        }
        _stack.UpdateLayout();
        UpdateShelf();
        if (!moving)
        {
            CompositionTarget.Rendering -= OnFrame;
            _animating = false;
        }
    }

    // ------------------------------------------------------------------ actions
    void Click(Tile t)
    {
        _label.IsOpen = false;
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
        IntPtr fg = Native.GetForegroundWindow();
        IntPtr active = WindowTracker.LastExternalForeground;
        bool isFront = live.Any(w => w.Hwnd == fg || w.Hwnd == active);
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
        var anim = new DoubleAnimation(0, -Base * 0.55, TimeSpan.FromMilliseconds(260))
        {
            AutoReverse = true, RepeatBehavior = new RepeatBehavior(3), EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
        };
        t.Bounce.BeginAnimation(TranslateTransform.YProperty, anim);
    }

    void ShowContextMenu(Tile t)
    {
        _label.IsOpen = false;
        var items = new List<object>();
        if (t.Kind == "trash")
        {
            items.Add(Ui.Item("Open", () => Click(t)));
            items.Add(Ui.Sep());
            items.Add(Ui.Item("Empty Bin", () => { Native.SHEmptyRecycleBin(IntPtr.Zero, null, 0); UpdateTrash(t); }, _trashCount != 0));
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
                string title = w.Title.Length > 50 ? w.Title[..50] + "…" : w.Title;
                items.Add(Ui.Item(title, () => WindowTracker.Activate(w.Hwnd), isChecked: w.Hwnd == WindowTracker.LastExternalForeground));
            }
            if (live.Count > 0) items.Add(Ui.Sep());
            items.Add(Ui.Item("New Window", () => LaunchNew(t)));
            bool pinned = t.Pinned != null;
            items.Add(Ui.Item("Keep in Dock", () => TogglePin(t), isChecked: pinned));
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
        menu.Closed += (_, _) => _menuOpen = false;
        Ui.ShowMenu(menu, t.Img, PlacementMode.Top, -10, -4);
    }

    void TogglePin(Tile t)
    {
        var pins = Settings.Current.Pinned ??= new List<DockItem>();
        if (t.Pinned != null) pins.Remove(t.Pinned);
        else
        {
            var w = t.Windows.FirstOrDefault();
            if (w == null) return;
            bool store = w.ExePath.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase) || w.ExePath.EndsWith("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase);
            if (store && !string.IsNullOrEmpty(w.Aumid))
                pins.Add(new DockItem { Name = t.Name, Launch = @"shell:AppsFolder\" + w.Aumid, Aumid = w.Aumid });
            else
                pins.Add(new DockItem { Name = t.Name, Launch = w.ExePath, ExePath = w.ExePath, Aumid = w.Aumid });
        }
        Settings.Commit();
    }

    // ------------------------------------------------------------------ drag to reorder / remove
    void DragMove(Point p)
    {
        if (_pressTile == null || _pressTile.Pinned == null) return;
        if (!_dragging)
        {
            if ((p - _pressPoint).Length < 8) return;
            _dragging = true;
            _label.IsOpen = false;
            _mouseX = double.NaN;
            ComputeTargets();
            Mouse.Capture(_icons);
        }
        _pressTile.Root.Opacity = _pressPoint.Y - p.Y > Base * 1.6 ? 0.35 : 0.75; // dragged far up → will be removed
        // live reorder among pinned tiles
        var pins = Settings.Current.Pinned!;
        int from = pins.IndexOf(_pressTile.Pinned);
        int to = InsertIndex(p.X, pins.Count);
        if (to != from && to >= 0)
        {
            pins.RemoveAt(from);
            pins.Insert(Math.Min(to, pins.Count), _pressTile.Pinned);
            int ti = _tiles.IndexOf(_pressTile);
            _tiles.RemoveAt(ti);
            _tiles.Insert(Math.Min(to, _tiles.Count), _pressTile);
            _stack.Children.Remove(_pressTile.Root);
            _stack.Children.Insert(Math.Min(to, _stack.Children.Count), _pressTile.Root);
        }
    }

    int InsertIndex(double x, int pinCount)
    {
        double b = Base;
        double total = _tiles.Sum(t => t.BaseWidth(b));
        double left = (_root.ActualWidth - total) / 2;
        for (int i = 0; i < pinCount; i++)
        {
            double w = _tiles[i].BaseWidth(b);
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
        t.Root.Opacity = 1;
        if (_pressPoint.Y - p.Y > Base * 1.6 && t.Pinned != null) Settings.Current.Pinned!.Remove(t.Pinned);
        Settings.Commit();
    }

    void OnDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
        var pins = Settings.Current.Pinned ??= new List<DockItem>();
        foreach (var f in files)
        {
            string ext = System.IO.Path.GetExtension(f).ToLowerInvariant();
            if (ext is not (".exe" or ".lnk" or ".appref-ms")) continue;
            string? exe = ext == ".exe" ? f : ResolveShortcut(f);
            if (pins.Any(p => p.Launch.Equals(f, StringComparison.OrdinalIgnoreCase))) continue;
            pins.Add(new DockItem { Name = System.IO.Path.GetFileNameWithoutExtension(f), Launch = f, ExePath = exe });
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
        return IconLoader.Get(TrashId, 256);
    }

    void UpdateTrash(Tile t)
    {
        var info = new Native.SHQUERYRBINFO { cbSize = Marshal.SizeOf<Native.SHQUERYRBINFO>() };
        long count = Native.SHQueryRecycleBin(null, ref info) == 0 ? info.i64NumItems : 0;
        bool changed = (count == 0) != (_trashCount == 0);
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

    // SHFileOperation → send to Recycle Bin
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd; public uint wFunc; public string pFrom; public string? pTo; public ushort fFlags;
        public bool fAnyOperationsAborted; public IntPtr hNameMappings; public string? lpszProgressTitle;
    }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHFileOperation(ref SHFILEOPSTRUCT op);

    static void RecycleFiles(string[] files)
    {
        var op = new SHFILEOPSTRUCT { wFunc = 3 /*FO_DELETE*/, pFrom = string.Join("\0", files) + "\0\0", fFlags = 0x40 /*ALLOWUNDO*/ | 0x10 /*NOCONFIRMATION*/ };
        SHFileOperation(ref op);
    }
}
