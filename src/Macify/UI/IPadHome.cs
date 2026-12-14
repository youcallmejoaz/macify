using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Macify.Core;

namespace Macify.UI;

/// <summary>
/// Tablet mode's home screen: the desktop *is* Launchpad. Every app in pages behind all windows, finger-sized,
/// always centred (portrait too). Same arrangement as Launchpad in laptop mode.
///   swipe sideways = next page · swipe down = Search · tap = open
///   touch and hold = jiggle: drag to rearrange (hold at an edge to change page), drop on the Dock to keep it there, Done
/// No scroll views or manipulation inside, so a drag works wherever it starts.
/// </summary>
public sealed class IPadHomeWindow : Window
{
    const double TopBar = 48, BottomBar = 140;

    static readonly SolidColorBrush White = Frozen(Colors.White);
    static SolidColorBrush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    readonly Grid _root = new();
    readonly Canvas _viewport = new() { ClipToBounds = true, Background = Brushes.Transparent };
    readonly StackPanel _strip = new() { Orientation = Orientation.Horizontal };
    readonly TranslateTransform _stripX = new();
    readonly StackPanel _dots = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 10, 0, 0) };
    readonly Button _done;
    readonly TextBlock _empty;

    List<CatalogApp> _apps = new();
    readonly List<Tile> _tiles = new();
    int _cols, _rows, _pages, _page;
    double _cellW, _cellH, _icon, _pageH, _gridLeft, _gridTop;
    bool _closing, _editing;

    sealed class Tile
    {
        public CatalogApp App = null!;
        public int Index;
        public FrameworkElement Root = null!;
        public Image Img = null!;
        public RotateTransform Wiggle = new();
    }

    public static IPadHomeWindow Create()
    {
        var w = new IPadHomeWindow();
        w.Open();
        return w;
    }

    IPadHomeWindow()
    {
        Title = "Home Screen";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        UseLayoutRounding = true;
        Background = new LinearGradientBrush(Color.FromRgb(0x3A, 0x4A, 0x6B), Color.FromRgb(0x1C, 0x1F, 0x2B), 90);
        // our own touch-and-hold; no Windows press-and-hold circle, no flicks, no manipulation anywhere
        Stylus.SetIsPressAndHoldEnabled(this, false);
        Stylus.SetIsFlicksEnabled(this, false);
        Stylus.SetIsTapFeedbackEnabled(this, false);

        _root.SetResourceReference(TextElement.FontFamilyProperty, "MacFont");
        var wall = new Image { Stretch = Stretch.UniformToFill, Source = Wallpaper() };
        RenderOptions.SetBitmapScalingMode(wall, BitmapScalingMode.LowQuality);
        _root.Children.Add(wall);
        _root.Children.Add(new Border { Background = Frozen(Color.FromArgb(0x18, 0, 0, 0)) });

        var content = new Grid();
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(TopBar) });
        content.RowDefinitions.Add(new RowDefinition());
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(BottomBar) });
        _strip.RenderTransform = _stripX;
        _viewport.Children.Add(_strip);
        Grid.SetRow(_viewport, 1);
        content.Children.Add(_viewport);
        Grid.SetRow(_dots, 2);
        content.Children.Add(_dots);
        _empty = Ui.Text("Loading apps…", 16); _empty.Foreground = Frozen(Color.FromArgb(0xC0, 0xFF, 0xFF, 0xFF));
        _empty.HorizontalAlignment = HorizontalAlignment.Center; _empty.VerticalAlignment = VerticalAlignment.Center; _empty.IsHitTestVisible = false;
        Grid.SetRow(_empty, 1);
        content.Children.Add(_empty);
        _root.Children.Add(content);

        var doneText = Ui.Text("Done", 16, FontWeights.SemiBold); doneText.Foreground = Brushes.Black;
        _done = Ui.Plain(new Border { Child = doneText, Background = Frozen(Color.FromArgb(0xEE, 0xF2, 0xF2, 0xF7)), CornerRadius = new CornerRadius(18), Padding = new Thickness(22, 9, 22, 9) }, () => SetEditing(false));
        _done.HorizontalAlignment = HorizontalAlignment.Right; _done.VerticalAlignment = VerticalAlignment.Top;
        _done.Margin = new Thickness(0, TopBar + 6, 28, 0); _done.Visibility = Visibility.Collapsed;
        _root.Children.Add(_done);
        Content = _root;

        SourceInitialized += (_, _) =>
        {
            var h = new WindowInteropHelper(this).Handle;
            Native.AddExStyle(h, Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE);
            HwndSource.FromHwnd(h)?.AddHook(KeepAtBottom);
        };
        PreviewMouseLeftButtonDown += OnDown;
        PreviewMouseMove += OnMove;
        PreviewMouseLeftButtonUp += OnUp;
        LostMouseCapture += (_, _) => { if (_pressed && !_releasing) Cancel(); };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape && _editing) { SetEditing(false); e.Handled = true; } };
        Closed += (_, _) => { AppCatalog.Loaded -= OnCatalog; _ghost?.Close(); };
        _long = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Input, (_, _) => LongPress(), Dispatcher) { IsEnabled = false };
        // touchpad: two-finger swipe follows the fingers; a wheel notch flips one page
        new WheelPager(this, () => _page, () => _pages,
            off => { _stripX.BeginAnimation(TranslateTransform.XProperty, null); _stripX.X = -_page * Width - off; },
            p => GoTo(p, true), () => _mode == "" && _ghost == null);
    }

    // ------------------------------------------------------------------ layout
    void Open()
    {
        var (b, _, scale) = Native.PrimaryMonitor();
        Left = b.Left / scale; Top = b.Top / scale; Width = b.Width / scale; Height = b.Height / scale;
        _pageH = Height - TopBar - BottomBar;
        _viewport.Width = Width; _viewport.Height = _pageH;
        bool portrait = Height > Width;
        // finger-sized cells; columns from the width, rows from the height, grid centred both ways
        double targetCell = portrait ? 128 : 140;
        _cols = Math.Clamp((int)(Width * 0.9 / targetCell), portrait ? 4 : 5, portrait ? 6 : 8);
        _rows = Math.Clamp((int)(_pageH / 126), 3, 7);
        _cellW = Math.Floor(Math.Min(170, Width * 0.92 / _cols));
        _cellH = Math.Floor(Math.Min(_pageH / _rows, _cellW * 1.05));
        _icon = Math.Floor(Math.Clamp(Math.Min(_cellW * 0.58, _cellH * 0.6), 56, 92));
        _gridLeft = Math.Floor((Width - _cols * _cellW) / 2);
        _gridTop = Math.Floor((_pageH - _rows * _cellH) / 2);

        AppCatalog.Loaded += OnCatalog;
        if (AppCatalog.IsLoaded) Load(); else _ = AppCatalog.RefreshAsync();

        Show();
        Native.SetWindowPos(new WindowInteropHelper(this).Handle, Native.HWND_BOTTOM, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
    }

    void OnCatalog() { if (!_closing) Load(); }

    static readonly string[] Junk = { "uninstall", "readme", "read me", "release notes", "documentation", "website", "help", "license", "changelog", "manual" };

    /// <summary>Every app, in your Launchpad order (shared with laptop mode); apps not placed yet follow alphabetically.</summary>
    void Load()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var all = AppCatalog.Apps
            .Where(a => !string.IsNullOrWhiteSpace(a.Name) && !Junk.Any(j => a.Name.Contains(j, StringComparison.OrdinalIgnoreCase)))
            .Where(a => !a.Id.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            .OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .Where(a => seen.Add(a.Name))
            .ToList();
        var order = Settings.Current.LaunchpadOrder;
        if (order is { Count: > 0 })
        {
            var rank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < order.Count; i++) rank.TryAdd(order[i], i);
            all = all.Select((a, i) => (a, r: rank.TryGetValue(a.Id, out var r) ? r : order.Count + i)).OrderBy(x => x.r).Select(x => x.a).ToList();
        }
        _apps = all;
        Build();
    }

    int PerPage => _cols * _rows;

    Point CellPos(int i)
    {
        int k = i % PerPage;
        return new Point(_gridLeft + (k % _cols) * _cellW, _gridTop + (k / _cols) * _cellH);
    }

    void Build()
    {
        _strip.Children.Clear();
        _tiles.Clear();
        _pages = Math.Max(1, (int)Math.Ceiling(_apps.Count / (double)PerPage));
        var pages = new List<Canvas>();
        for (int p = 0; p < _pages; p++)
        {
            var c = new Canvas { Width = Width, Height = _pageH, Background = Brushes.Transparent };
            pages.Add(c); _strip.Children.Add(c);
        }
        for (int i = 0; i < _apps.Count; i++)
        {
            var t = MakeTile(_apps[i], i);
            var pos = CellPos(i);
            Canvas.SetLeft(t.Root, pos.X); Canvas.SetTop(t.Root, pos.Y);
            pages[i / PerPage].Children.Add(t.Root);
            _tiles.Add(t);
        }
        _empty.Visibility = _apps.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_editing) foreach (var t in _tiles) Wiggle(t, true);
        _page = Math.Min(_page, _pages - 1);
        BuildDots();
        GoTo(_page, false);
    }

    Tile MakeTile(CatalogApp app, int index)
    {
        var t = new Tile { App = app, Index = index };
        var img = new Image { Width = _icon, Height = _icon, HorizontalAlignment = HorizontalAlignment.Center, RenderTransform = t.Wiggle, RenderTransformOrigin = new Point(0.5, 0.5) };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
        t.Img = img;
        var label = Ui.Text(app.Name, 12.5, FontWeights.Medium);
        label.Foreground = White;
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        label.TextAlignment = TextAlignment.Center;
        label.MaxWidth = _cellW - 12;
        label.HorizontalAlignment = HorizontalAlignment.Center;
        label.Margin = new Thickness(0, 6, 0, 0);
        label.Effect = new DropShadowEffect { BlurRadius = 4, ShadowDepth = 0.5, Opacity = 0.5, RenderingBias = RenderingBias.Performance };
        var stack = new StackPanel { Width = _cellW, Margin = new Thickness(0, Math.Max(0, (_cellH - _icon - 26) / 2), 0, 0) };
        stack.Children.Add(img); stack.Children.Add(label);
        var root = new Border { Child = stack, Width = _cellW, Height = _cellH, Background = Brushes.Transparent, Tag = t };
        root.MouseRightButtonUp += (_, e) => { e.Handled = true; if (!_editing) Menu(app, root); };
        t.Root = root;
        // icons arrive in the background so the grid appears instantly; the visible page first
        bool soon = index / Math.Max(1, PerPage) == _page;
        Dispatcher.BeginInvoke(() =>
        {
            if (_closing || img.Source != null) return;
            var raw = IconLoader.Get(app.Launch, 128) ?? (app.ExePath != null ? IconLoader.Get(app.ExePath, 128) : null);
            img.Source = Settings.Current.MacIcons ? IconStyler.Style(raw, 128) : raw;
        }, soon ? DispatcherPriority.Background : DispatcherPriority.ApplicationIdle);
        return t;
    }

    void Launch(Tile t)
    {
        // a quick press-in on the icon, then the app opens full screen
        var st = new ScaleTransform(1, 1, _icon / 2, _icon / 2);
        t.Img.RenderTransform = new TransformGroup { Children = { t.Wiggle, st } };
        var a = new DoubleAnimation(0.86, TimeSpan.FromMilliseconds(90)) { AutoReverse = true };
        a.Completed += (_, _) => t.Img.RenderTransform = t.Wiggle;
        st.BeginAnimation(ScaleTransform.ScaleXProperty, a);
        st.BeginAnimation(ScaleTransform.ScaleYProperty, a);
        Shell.Current?.NotifyLaunch(t.App);
        AppCatalog.Launch(t.App.Launch);
    }

    void Menu(CatalogApp app, FrameworkElement target)
    {
        var pins = Settings.Current.Pinned ??= new List<DockItem>();
        bool Pinned(DockItem p) => p.Launch.Equals(app.Launch, StringComparison.OrdinalIgnoreCase)
            || (app.ExePath != null && app.ExePath.Equals(p.ExePath, StringComparison.OrdinalIgnoreCase))
            || (app.IsStore && app.Id.Equals(p.Aumid, StringComparison.OrdinalIgnoreCase));
        bool inDock = pins.Any(Pinned);
        var items = new List<object>
        {
            Ui.Item("Open", () => { var t = _tiles.FirstOrDefault(x => x.App == app); if (t != null) Launch(t); }),
            Ui.Sep(),
            Ui.Item(inDock ? "Remove from Dock" : "Keep in Dock", () =>
            {
                if (inDock) pins.RemoveAll(Pinned); else pins.Add(DockItemFor(app));
                Settings.Commit();
            }),
            Ui.Item("Rearrange Apps", () => SetEditing(true)),
        };
        if (!string.IsNullOrEmpty(app.ExePath) && File.Exists(app.ExePath)) items.Add(Ui.Item("Show in File Explorer", () => AppCatalog.Reveal(app.ExePath!)));
        items.Add(Ui.Sep());
        items.Add(Ui.Item("Uninstall…", () => AppCatalog.Open("ms-settings:appsfeatures")));
        Ui.ShowMenu(Ui.Menu(items), target, PlacementMode.MousePoint, 0, 0);
    }

    static DockItem DockItemFor(CatalogApp a) => new() { Name = a.Name, Launch = a.Launch, ExePath = a.ExePath, Aumid = a.IsStore ? a.Id : null };

    // ------------------------------------------------------------------ jiggle
    void SetEditing(bool on)
    {
        if (_editing == on) return;
        _editing = on;
        _done.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        foreach (var t in _tiles) Wiggle(t, on);
    }

    static readonly Random Rng = new();

    static void Wiggle(Tile t, bool on)
    {
        if (!on) { t.Wiggle.BeginAnimation(RotateTransform.AngleProperty, null); t.Wiggle.Angle = 0; return; }
        var a = new DoubleAnimation(-2.2, 2.2, TimeSpan.FromMilliseconds(125 + Rng.Next(30)))
        {
            AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, BeginTime = TimeSpan.FromMilliseconds(Rng.Next(120)),
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        };
        Timeline.SetDesiredFrameRate(a, 30);
        t.Wiggle.BeginAnimation(RotateTransform.AngleProperty, a);
    }

    /// <summary>Leave jiggle mode (going home, tablet mode ending).</summary>
    public void Reset() => SetEditing(false);

    // ------------------------------------------------------------------ paging
    void BuildDots()
    {
        _dots.Children.Clear();
        if (_pages <= 1) return;
        for (int i = 0; i < _pages; i++)
        {
            int p = i;
            var hit = new Border
            {
                Child = new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(4), Background = White },
                Background = Brushes.Transparent, Padding = new Thickness(6), Tag = "dot",
            };
            hit.MouseLeftButtonUp += (_, e) => { if (_mode != "" || _moved) return; e.Handled = true; GoTo(p, true); };
            _dots.Children.Add(hit);
        }
        UpdateDots();
    }

    void UpdateDots()
    {
        for (int i = 0; i < _dots.Children.Count; i++)
            ((Border)_dots.Children[i]).Child.Opacity = i == _page ? 0.95 : 0.38;
    }

    void GoTo(int page, bool animate)
    {
        _page = Math.Clamp(page, 0, _pages - 1);
        double to = -_page * Width;
        if (animate)
        {
            var a = new DoubleAnimation(to, TimeSpan.FromMilliseconds(280)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
            Timeline.SetDesiredFrameRate(a, 60);
            _stripX.BeginAnimation(TranslateTransform.XProperty, a);
        }
        else { _stripX.BeginAnimation(TranslateTransform.XProperty, null); _stripX.X = to; }
        UpdateDots();
    }

    // ------------------------------------------------------------------ touch: everything goes through these three handlers
    Point _down;
    long _downAt;
    bool _pressed, _moved, _releasing;
    string _mode = "";                  // "" | page | search | drag | none
    Tile? _pressTile;
    readonly DispatcherTimer _long;
    Window? _ghost;
    long _edgeSince;

    static Tile? TileFrom(object src)
    {
        for (var d = src as DependencyObject; d != null; d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is FrameworkElement { Tag: Tile t }) return t;
        return null;
    }

    static bool OnDoneOrDot(object src)
    {
        for (var d = src as DependencyObject; d != null; d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is Button || d is FrameworkElement { Tag: "dot" }) return true;
        return false;
    }

    void OnDown(object sender, MouseButtonEventArgs e)
    {
        if (OnDoneOrDot(e.OriginalSource)) return; // the button / dots handle themselves
        _down = e.GetPosition(this); _downAt = Environment.TickCount64;
        _pressed = true; _moved = false; _mode = "";
        _pressTile = TileFrom(e.OriginalSource);
        _long.Stop(); _long.Start();
        CaptureMouse(); // the whole gesture is ours, wherever it started and wherever it goes
        e.Handled = true;
    }

    void LongPress()
    {
        _long.Stop();
        if (!_pressed || _moved) return;
        _mode = "held";
        SetEditing(true);
    }

    void OnMove(object sender, MouseEventArgs e)
    {
        if (!_pressed) return;
        var p = e.GetPosition(this);
        double dx = p.X - _down.X, dy = p.Y - _down.Y;
        if (!_moved && Math.Abs(dx) + Math.Abs(dy) > 10) { _moved = true; _long.Stop(); }
        if (!_moved) return;
        if (_mode is "" or "held")
        {
            if (_editing && _pressTile != null) { _mode = "drag"; StartGhost(_pressTile, p); }
            else if (Math.Abs(dx) > Math.Abs(dy)) _mode = "page";
            else if (dy > 0 && !_editing) _mode = "search";
            else _mode = "none";
        }
        switch (_mode)
        {
            case "page":
                _stripX.BeginAnimation(TranslateTransform.XProperty, null);
                _stripX.X = -_page * Width + dx * ((_page == 0 && dx > 0) || (_page == _pages - 1 && dx < 0) ? 0.3 : 1);
                break;
            case "drag": MoveGhost(p); break;
        }
    }

    void OnUp(object sender, MouseButtonEventArgs e)
    {
        _long.Stop();
        if (!_pressed) return;
        _pressed = false;
        var p = e.GetPosition(this);
        double dx = p.X - _down.X, dy = p.Y - _down.Y;
        string mode = _mode; _mode = "";
        Release();
        e.Handled = true;
        switch (mode)
        {
            case "page":
            {
                // a quick flick turns the page even when short
                double ms = Math.Max(1, Environment.TickCount64 - _downAt), v = dx / ms;
                int dir = dx < -Width * 0.15 || v < -0.5 ? 1 : dx > Width * 0.15 || v > 0.5 ? -1 : 0;
                GoTo(_page + dir, true);
                return;
            }
            case "search":
                if (dy > 60) Shell.Current?.ToggleSpotlight(); // swipe down = Search
                return;
            case "drag": DropGhost(p); return;
            case "held": return; // that press started jiggle mode
        }
        if (_moved) return;
        // a tap
        if (_pressTile != null) { if (!_editing) Launch(_pressTile); }
        else if (_editing) SetEditing(false);
    }

    void Release()
    {
        if (!IsMouseCaptured) return;
        _releasing = true;
        try { ReleaseMouseCapture(); } finally { _releasing = false; }
    }

    void Cancel()
    {
        _long.Stop();
        _pressed = false;
        if (_mode == "page") GoTo(_page, true);
        if (_mode == "drag") { _ghost?.Close(); _ghost = null; Build(); }
        _mode = "";
    }

    // ------------------------------------------------------------------ drag an icon: rearrange, change page, or drop on the Dock
    void StartGhost(Tile t, Point p)
    {
        t.Root.Opacity = 0.25;
        double s = _icon * 1.15;
        var img = new Image { Source = t.Img.Source, Width = s, Height = s, Opacity = 0.95,
            Effect = new DropShadowEffect { BlurRadius = 16, ShadowDepth = 3, Opacity = 0.35 } };
        // its own topmost window, so it floats above the Dock too
        _ghost = new Window
        {
            WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent, ShowInTaskbar = false,
            Topmost = true, ShowActivated = false, Width = s + 20, Height = s + 20, Content = img, IsHitTestVisible = false,
        };
        _ghost.SourceInitialized += (_, _) => Native.AddExStyle(new WindowInteropHelper(_ghost).Handle, Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | 0x20 /*WS_EX_TRANSPARENT*/);
        MoveGhost(p);
        _ghost.Show();
    }

    void MoveGhost(Point p)
    {
        if (_ghost == null) return;
        _ghost.Left = Left + p.X - _ghost.Width / 2; _ghost.Top = Top + p.Y - _ghost.Height / 2;
        // hold at the left/right edge to move to the next page
        bool edge = p.X < 36 || p.X > Width - 36;
        if (!edge) { _edgeSince = 0; return; }
        if (_edgeSince == 0) { _edgeSince = Environment.TickCount64; return; }
        if (Environment.TickCount64 - _edgeSince > 600) { _edgeSince = 0; GoTo(_page + (p.X < 36 ? -1 : 1), true); }
    }

    void DropGhost(Point p)
    {
        _ghost?.Close(); _ghost = null;
        var t = _pressTile;
        if (t == null) { Build(); return; }
        // onto the Dock: keep it there (the icon stays here too, like Launchpad)
        var screen = new Point(Left + p.X, Top + p.Y);
        if (Shell.Current?.DockContains(screen) == true)
        {
            Shell.Current.PinToDock(DockItemFor(t.App), screen.X);
            Build();
            return;
        }
        // into the grid: the cell under the finger on the page now showing
        double y = p.Y - TopBar - _gridTop;
        int col = Math.Clamp((int)((p.X - _gridLeft) / _cellW), 0, _cols - 1), row = Math.Clamp((int)(y / _cellH), 0, _rows - 1);
        int target = Math.Clamp(_page * PerPage + row * _cols + col, 0, _apps.Count - 1);
        if (target != t.Index)
        {
            _apps.RemoveAt(t.Index);
            _apps.Insert(target, t.App);
            Settings.Current.LaunchpadOrder = _apps.Select(a => a.Id).ToList();
            Settings.Commit();
        }
        Build();
    }

    /// <summary>An app dragged out of the Dock: move its icon to the cell under the drop point (screen DIPs).</summary>
    public void PlaceApp(DockItem item, Point screen)
    {
        int from = _apps.FindIndex(a =>
            a.Launch.Equals(item.Launch, StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrEmpty(item.Aumid) && a.IsStore && a.Id.Equals(item.Aumid, StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrEmpty(item.ExePath) && item.ExePath.Equals(a.ExePath, StringComparison.OrdinalIgnoreCase)));
        if (from < 0) return; // not on the home screen (e.g. a folder or file pin)
        var p = new Point(screen.X - Left, screen.Y - Top);
        double y = p.Y - TopBar - _gridTop;
        if (p.X < 0 || p.X > Width || y < 0) return;
        int col = Math.Clamp((int)((p.X - _gridLeft) / _cellW), 0, _cols - 1), row = Math.Clamp((int)(y / _cellH), 0, _rows - 1);
        int target = Math.Clamp(_page * PerPage + row * _cols + col, 0, _apps.Count - 1);
        if (target == from) return;
        var app = _apps[from];
        _apps.RemoveAt(from);
        _apps.Insert(target, app);
        Settings.Current.LaunchpadOrder = _apps.Select(a => a.Id).ToList();
        Settings.Commit();
        Build();
    }

    // ------------------------------------------------------------------ window plumbing
    static ImageSource? Wallpaper()
    {
        try
        {
            string? wp = Personalize.CurrentWallpaper();
            if (string.IsNullOrEmpty(wp) || !File.Exists(wp))
                wp = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Microsoft\Windows\Themes\TranscodedWallpaper");
            if (!File.Exists(wp)) return null;
            var bi = new BitmapImage();
            bi.BeginInit(); bi.UriSource = new Uri(wp); bi.DecodePixelWidth = 1920; bi.CacheOption = BitmapCacheOption.OnLoad; bi.EndInit();
            bi.Freeze();
            return bi;
        }
        catch { return null; }
    }

    static bool _allowTop;

    /// <summary>Bring the home screen back after Windows' "Show desktop" (Win+D, three-finger swipe down), which puts
    /// the plain desktop over every window that isn't topmost. The home screen goes topmost and takes the focus for a
    /// moment, which ends that mode, then returns to the bottom, under the apps.</summary>
    public void Resurface()
    {
        var h = new WindowInteropHelper(this).Handle;
        if (h == IntPtr.Zero || _allowTop) return;
        _allowTop = true;
        if (Native.IsIconic(h)) Native.ShowWindow(h, Native.SW_SHOWNOACTIVATE);
        Native.RemoveExStyle(h, Native.WS_EX_NOACTIVATE);
        Native.SetWindowPos(h, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE);
        WindowTracker.Activate(h);
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            Native.AddExStyle(h, Native.WS_EX_NOACTIVATE);
            Native.SetWindowPos(h, Native.HWND_NOTOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
            _allowTop = false;
            Native.SetWindowPos(h, Native.HWND_BOTTOM, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE); // KeepAtBottom puts it just above the desktop
        };
        t.Start();
    }

    static IntPtr KeepAtBottom(IntPtr hwnd, int msg, IntPtr w, IntPtr l, ref bool handled)
    {
        const int WM_WINDOWPOSCHANGING = 0x0046;
        if (msg == WM_WINDOWPOSCHANGING && !_allowTop)
        {
            var pos = System.Runtime.InteropServices.Marshal.PtrToStructure<WINDOWPOS>(l);
            if ((pos.flags & 0x4 /*SWP_NOZORDER*/) == 0)
            {
                // "bottom" means just above Windows' desktop: after Show desktop the desktop window sits higher than usual,
                // and the very bottom would be underneath it
                IntPtr desk = Native.FindWindow("Progman", null);
                IntPtr above = desk == IntPtr.Zero ? IntPtr.Zero : Native.GetWindow(desk, 3 /*GW_HWNDPREV*/);
                if (above == hwnd) pos.flags |= 0x4; // already there
                else pos.hwndInsertAfter = above != IntPtr.Zero ? above : Native.HWND_BOTTOM;
                System.Runtime.InteropServices.Marshal.StructureToPtr(pos, l, false);
            }
        }
        return IntPtr.Zero;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct WINDOWPOS { public IntPtr hwnd, hwndInsertAfter; public int x, y, cx, cy; public uint flags; }

    public void CloseHome() { _closing = true; Close(); }
}
