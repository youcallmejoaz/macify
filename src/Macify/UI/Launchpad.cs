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
/// Launchpad: every installed app as a paged grid over the blurred wallpaper, with search. Replaces the Start menu.
/// Opaque window (no per-pixel transparency) so it stays cheap even at 4K; created on open and thrown away on close.
/// </summary>
public sealed class LaunchpadWindow : Window
{
    double Cell = 132, IconSize = 76;
    /// <summary>iPad home screen mode: lives behind every window, sharp wallpaper, never closes itself.</summary>
    readonly bool _home;

    static ImageSource? _wallCache;
    static string _wallKey = "";

    readonly Grid _root;
    readonly Grid _content;
    readonly ScaleTransform _zoom = new(1.06, 1.06);
    readonly TextBox _search;
    readonly TextBlock _placeholder;
    readonly Canvas _viewport;
    readonly StackPanel _strip;
    readonly TranslateTransform _stripX = new();
    readonly StackPanel _dots;
    readonly TextBlock _empty;

    List<CatalogApp> _all = new();
    List<CatalogApp> _shown = new();
    readonly List<Border> _tiles = new();
    int _cols, _rows, _page, _pages, _selected = -1;
    double _pageW, _pageH;
    bool _closing;

    public static LaunchpadWindow? Current { get; private set; }

    public static void Toggle()
    {
        if (Current != null) { Current.Dismiss(); return; }
        Current = new LaunchpadWindow();
        Current.Open();
    }

    /// <summary>The iPad-style home screen (tablet mode). Shown behind all windows until tablet mode ends.</summary>
    public static LaunchpadWindow CreateHome()
    {
        var w = new LaunchpadWindow(home: true);
        w.Open();
        return w;
    }

    LaunchpadWindow(bool home = false)
    {
        _home = home;
        if (home) { Cell = 150; IconSize = 84; }
        Title = "Launchpad";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = !home;
        Background = new LinearGradientBrush(Color.FromRgb(0x3A, 0x4A, 0x6B), Color.FromRgb(0x1C, 0x1F, 0x2B), 90);
        UseLayoutRounding = true;

        _root = new Grid();
        var wall = new Image { Stretch = Stretch.UniformToFill, Source = Wallpaper(home ? 1920 : 480) };
        if (!home) wall.Effect = new BlurEffect { Radius = 28, RenderingBias = RenderingBias.Performance };
        RenderOptions.SetBitmapScalingMode(wall, BitmapScalingMode.LowQuality);
        _root.Children.Add(wall);
        _root.Children.Add(new Border { Background = new SolidColorBrush(home ? Color.FromArgb(0x1A, 0, 0, 0) : Color.FromArgb(0x66, 0x10, 0x10, 0x14)) });

        _content = new Grid { RenderTransform = _zoom, RenderTransformOrigin = new Point(0.5, 0.5), Opacity = 0 };
        // home: status bar on top, page dots just above the Dock (which is ~110 tall in tablet mode)
        _content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(home ? 48 : 110) });
        _content.RowDefinitions.Add(new RowDefinition());
        _content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(home ? 140 : 70) });
        _root.Children.Add(_content);

        // search field
        var searchBox = new Grid { Width = 260, Height = 30, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 22) };
        searchBox.Children.Add(new Border { CornerRadius = new CornerRadius(8), Background = new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF)), BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)), BorderThickness = new Thickness(0.5) });
        var icon = Ui.Text("⌕", 15); icon.Foreground = new SolidColorBrush(Color.FromArgb(0xB0, 0xFF, 0xFF, 0xFF)); icon.Margin = new Thickness(10, 0, 0, 1); icon.VerticalAlignment = VerticalAlignment.Center;
        searchBox.Children.Add(icon);
        _placeholder = Ui.Text("Search", 14); _placeholder.Foreground = new SolidColorBrush(Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF));
        _placeholder.Margin = new Thickness(30, 0, 0, 1); _placeholder.VerticalAlignment = VerticalAlignment.Center; _placeholder.IsHitTestVisible = false;
        searchBox.Children.Add(_placeholder);
        _search = new TextBox
        {
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), Foreground = Brushes.White, CaretBrush = Brushes.White,
            FontSize = 14, Margin = new Thickness(27, 0, 8, 0), VerticalContentAlignment = VerticalAlignment.Center, FocusVisualStyle = null,
        };
        _search.SetResourceReference(TextElement.FontFamilyProperty, "MacFont");
        _search.TextChanged += (_, _) => { _placeholder.Visibility = _search.Text.Length == 0 ? Visibility.Visible : Visibility.Hidden; Filter(); };
        searchBox.Children.Add(_search);
        Grid.SetRow(searchBox, 0);
        if (home) searchBox.Visibility = Visibility.Hidden; // iPad home has no search field
        _content.Children.Add(searchBox);

        // paged grid
        _viewport = new Canvas { ClipToBounds = true, Background = Brushes.Transparent };
        _strip = new StackPanel { Orientation = Orientation.Horizontal, RenderTransform = _stripX };
        _viewport.Children.Add(_strip);
        Grid.SetRow(_viewport, 1);
        _content.Children.Add(_viewport);
        _empty = Ui.Text("", 16); _empty.Foreground = new SolidColorBrush(Color.FromArgb(0xB0, 0xFF, 0xFF, 0xFF));
        _empty.HorizontalAlignment = HorizontalAlignment.Center; _empty.VerticalAlignment = VerticalAlignment.Center; _empty.IsHitTestVisible = false;
        Grid.SetRow(_empty, 1);
        _content.Children.Add(_empty);

        _dots = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 14, 0, 0) };
        Grid.SetRow(_dots, 2);
        _content.Children.Add(_dots);

        Content = _root;
        _root.SetResourceReference(TextElement.FontFamilyProperty, "MacFont");

        SourceInitialized += (_, _) =>
        {
            var h = new WindowInteropHelper(this).Handle;
            Native.AddExStyle(h, Native.WS_EX_TOOLWINDOW | (home ? Native.WS_EX_NOACTIVATE : 0));
            if (home) HwndSource.FromHwnd(h)?.AddHook(KeepAtBottom);
        };
        Deactivated += (_, _) => { if (!_home && !_closing && !_menuOpen) Dismiss(); };
        // swipe between pages with a finger (or a mouse drag)
        PreviewMouseLeftButtonDown += (_, e) =>
        {
            _dragStart = e.GetPosition(this); _dragging = false; _swiped = false; _pressed = true;
            _pressIdx = TileFrom(e.OriginalSource)?.Tag is int i ? i : -1;
            if (_search.Text.Length == 0) { _hold.Stop(); _hold.Start(); } // Mac: click and hold to jiggle (rearrange)
        };
        PreviewMouseMove += (_, e) =>
        {
            if (!_pressed || e.LeftButton != MouseButtonState.Pressed) { _pressed = false; _hold.Stop(); return; }
            double dx = e.GetPosition(this).X - _dragStart.X, dy = e.GetPosition(this).Y - _dragStart.Y;
            if (Math.Abs(dx) + Math.Abs(dy) > 8) _hold.Stop();
            if (_editing && _pressIdx >= 0 && (_ghost != null || Math.Abs(dx) + Math.Abs(dy) > 6))
            {
                if (_ghost == null) StartGhost();
                MoveGhost(e.GetPosition(this));
                return;
            }
            if (!_dragging && Math.Abs(dx) > 24 && Math.Abs(dx) > Math.Abs(dy)) { _dragging = true; CaptureMouse(); }
            if (_dragging)
            {
                _stripX.BeginAnimation(TranslateTransform.XProperty, null);
                _stripX.X = -_page * Width + dx * ((_page == 0 && dx > 0) || (_page == _pages - 1 && dx < 0) ? 0.3 : 1); // rubber-band at the ends
            }
        };
        PreviewMouseLeftButtonUp += (_, e) =>
        {
            _pressed = false;
            _hold.Stop();
            if (_ghost != null) { DropGhost(e.GetPosition(this)); _swiped = true; e.Handled = true; return; }
            if (!_dragging) return;
            _dragging = false; _swiped = true;
            ReleaseMouseCapture();
            double dx = e.GetPosition(this).X - _dragStart.X;
            GoTo(dx < -Width * 0.12 ? _page + 1 : dx > Width * 0.12 ? _page - 1 : _page, true);
            e.Handled = true;
        };
        PreviewKeyDown += OnKey;
        new WheelPager(this, () => _page, () => _pages,
            off => { _stripX.BeginAnimation(TranslateTransform.XProperty, null); _stripX.X = -_page * Width - off; },
            p => GoTo(p, true), () => !_dragging && _ghost == null);
        _ghostLayer = new Canvas { IsHitTestVisible = false };
        _root.Children.Add(_ghostLayer);
        _hold = new DispatcherTimer(TimeSpan.FromMilliseconds(600), DispatcherPriority.Input, (_, _) => HoldFired(), Dispatcher) { IsEnabled = false };
        // a click on empty space closes, like macOS
        _root.MouseLeftButtonUp += (_, e) => { if (_editing && !_swiped && TileFrom(e.OriginalSource) == null) { SetEditing(false); return; } if (!_home && !_editing && !_swiped && !_closing && e.OriginalSource is not TextBox && TileFrom(e.OriginalSource) == null && !IsInside(e.OriginalSource, searchBox) && !IsInside(e.OriginalSource, _dots)) Dismiss(); };
        Closed += (_, _) => { if (Current == this) Current = null; AppCatalog.Loaded -= OnCatalogLoaded; };
    }

    static bool IsInside(object src, DependencyObject parent)
    {
        for (var d = src as DependencyObject; d != null; d = VisualTreeHelper.GetParent(d)) if (d == parent) return true;
        return false;
    }

    static ImageSource? Wallpaper(int decodeWidth = 480)
    {
        try
        {
            string? wp = Personalize.CurrentWallpaper();
            if (string.IsNullOrEmpty(wp) || !File.Exists(wp))
                wp = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Microsoft\Windows\Themes\TranscodedWallpaper");
            if (!File.Exists(wp)) return null;
            string key = wp + "|" + File.GetLastWriteTimeUtc(wp).Ticks + "|" + decodeWidth;
            if (key == _wallKey && _wallCache != null) return _wallCache;
            var bi = new BitmapImage();
            bi.BeginInit(); bi.UriSource = new Uri(wp); bi.DecodePixelWidth = decodeWidth; bi.CacheOption = BitmapCacheOption.OnLoad; bi.EndInit();
            bi.Freeze();
            _wallKey = key; _wallCache = bi;
            return bi;
        }
        catch { return null; }
    }

    // ------------------------------------------------------------------ open / close
    void Open()
    {
        var (b, _, scale) = Native.PrimaryMonitor();
        Left = b.Left / scale; Top = b.Top / scale; Width = b.Width / scale; Height = b.Height / scale;
        _pageW = Width - 120;
        _pageH = _home ? Height - 48 - 140 : Height - 110 - 70 - 40;
        _cols = Math.Clamp((int)(_pageW / Cell), 4, _home ? 8 : 9);
        _rows = Math.Clamp((int)(_pageH / RowH), 3, 6);
        _viewport.Width = Width; _viewport.Height = _pageH;

        if (_home) AppCatalog.Loaded += OnCatalogLoaded; // the home screen stays open: follow app installs
        if (AppCatalog.IsLoaded) LoadApps();
        else { _empty.Text = "Loading apps…"; if (!_home) AppCatalog.Loaded += OnCatalogLoaded; _ = AppCatalog.RefreshAsync(); }

        if (_home)
        {
            Show();
            Native.SetWindowPos(new WindowInteropHelper(this).Handle, Native.HWND_BOTTOM, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
            _content.Opacity = 1; _zoom.ScaleX = _zoom.ScaleY = 1;
            return;
        }
        Show();
        Activate();
        WindowTracker.Activate(new WindowInteropHelper(this).Handle);
        _search.Focus();
        Animate(true, null);
        AppCatalog.RefreshIfStale();
    }

    void OnCatalogLoaded() { if (!_closing) LoadApps(); }

    public void Dismiss(Action? then = null)
    {
        if (_closing) return;
        _closing = true;
        Animate(false, () => { Close(); then?.Invoke(); });
    }

    void Animate(bool opening, Action? done)
    {
        var dur = TimeSpan.FromMilliseconds(opening ? 180 : 140);
        var ease = new CubicEase { EasingMode = opening ? EasingMode.EaseOut : EasingMode.EaseIn };
        var fade = new DoubleAnimation(opening ? 1 : 0, dur) { EasingFunction = ease };
        var zoom = new DoubleAnimation(opening ? 1 : 1.06, dur) { EasingFunction = ease };
        Timeline.SetDesiredFrameRate(fade, 60); Timeline.SetDesiredFrameRate(zoom, 60);
        if (done != null) fade.Completed += (_, _) => done();
        _content.BeginAnimation(OpacityProperty, fade);
        _zoom.BeginAnimation(ScaleTransform.ScaleXProperty, zoom);
        _zoom.BeginAnimation(ScaleTransform.ScaleYProperty, zoom);
    }

    // ------------------------------------------------------------------ data
    static readonly string[] Junk = { "uninstall", "readme", "read me", "release notes", "documentation", "website", "help", "license", "changelog", "manual" };

    void LoadApps()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        _all = AppCatalog.Apps
            .Where(a => !string.IsNullOrWhiteSpace(a.Name) && !Junk.Any(j => a.Name.Contains(j, StringComparison.OrdinalIgnoreCase)))
            .Where(a => !a.Id.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            .OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .Where(a => seen.Add(a.Name))
            .ToList();
        // your own arrangement first (Mac keeps it); apps you haven't placed follow, newest installs last
        var order = Settings.Current.LaunchpadOrder;
        if (order is { Count: > 0 })
        {
            var rank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < order.Count; i++) rank.TryAdd(order[i], i);
            _all = _all.Select((a, i) => (a, r: rank.TryGetValue(a.Id, out var r) ? r : order.Count + i)).OrderBy(x => x.r).Select(x => x.a).ToList();
        }
        Filter();
    }

    void Filter()
    {
        string q = _search.Text.Trim();
        if (q.Length == 0) _shown = _all;
        else
        {
            _shown = _all
                .Select(a => (a, score: Score(a.Name, q)))
                .Where(x => x.score > 0)
                .OrderByDescending(x => x.score).ThenBy(x => x.a.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(x => x.a).ToList();
        }
        Build();
        Select(q.Length > 0 && _shown.Count > 0 ? 0 : -1);
    }

    static int Score(string name, string q)
    {
        if (name.StartsWith(q, StringComparison.CurrentCultureIgnoreCase)) return 3;
        if (name.Split(' ', '-', '.').Any(w => w.StartsWith(q, StringComparison.CurrentCultureIgnoreCase))) return 2;
        return name.Contains(q, StringComparison.CurrentCultureIgnoreCase) ? 1 : 0;
    }

    // ------------------------------------------------------------------ layout
    int PerPage => _cols * _rows;
    double RowH => _home ? 124 : Cell; // iPad rows are tighter than Launchpad's

    void Build()
    {
        _strip.Children.Clear();
        _tiles.Clear();
        _pages = Math.Max(1, (int)Math.Ceiling(_shown.Count / (double)PerPage));
        for (int p = 0; p < _pages; p++)
        {
            var page = new UniformGrid
            {
                Columns = _cols, Rows = _rows, Width = Width, Height = _pageH,
                Margin = new Thickness(0),
            };
            var inner = new Grid { Width = Width, Height = _pageH };
            page.Width = _cols * Cell; page.Height = _rows * RowH;
            page.HorizontalAlignment = HorizontalAlignment.Center; page.VerticalAlignment = _home ? VerticalAlignment.Center : VerticalAlignment.Top;
            inner.Children.Add(page);
            for (int i = p * PerPage; i < Math.Min(_shown.Count, (p + 1) * PerPage); i++) page.Children.Add(MakeTile(_shown[i], i));
            _strip.Children.Add(inner);
        }
        _empty.Text = _shown.Count == 0 ? (_search.Text.Length > 0 ? "No Results" : AppCatalog.IsLoaded ? "No apps found" : "Loading apps…") : "";
        _page = Math.Min(_page, _pages - 1);
        if (_search.Text.Length > 0) _page = 0;
        BuildDots();
        GoTo(_page, animate: false);
    }

    Border MakeTile(CatalogApp app, int index)
    {
        var img = new Image { Width = IconSize, Height = IconSize, Margin = new Thickness(0, 6, 0, 6) };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
        var label = Ui.Text(app.Name, 12);
        label.Foreground = Brushes.White;
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        label.TextAlignment = TextAlignment.Center;
        label.MaxWidth = Cell - 16;
        label.HorizontalAlignment = HorizontalAlignment.Center;
        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 4, 0, 0) };
        stack.Children.Add(img);
        stack.Children.Add(label);
        var tile = new Border { Child = stack, CornerRadius = new CornerRadius(14), Margin = new Thickness(8, 2, 8, 2), Background = Brushes.Transparent, Tag = index, Cursor = Cursors.Hand, ToolTip = app.Name };
        if (!_home) tile.MouseEnter += (_, _) => Select(index); // no hover highlight on a touch home screen
        tile.MouseLeftButtonDown += (_, e) => { e.Handled = true; tile.Opacity = 0.6; };
        tile.MouseLeave += (_, _) => tile.Opacity = 1;
        tile.MouseLeftButtonUp += (_, e) => { e.Handled = true; tile.Opacity = 1; if (!_swiped && !_editing) LaunchApp(app); };
        img.RenderTransform = new RotateTransform(); img.RenderTransformOrigin = new Point(0.5, 0.5);
        if (_editing) Wiggle(img, true);
        tile.MouseRightButtonUp += (_, e) => { e.Handled = true; ShowMenu(app, tile); };
        _tiles.Add(tile);

        // icons arrive in the background so the grid appears instantly
        Dispatcher.BeginInvoke(() =>
        {
            if (_closing || img.Source != null) return;
            var raw = IconLoader.Get(app.Launch, 128) ?? (app.ExePath != null ? IconLoader.Get(app.ExePath, 128) : null);
            img.Source = Settings.Current.MacIcons ? IconStyler.Style(raw, 128) : raw;
        }, index / PerPage == _page ? DispatcherPriority.Background : DispatcherPriority.ApplicationIdle);
        return tile;
    }

    void BuildDots()
    {
        _dots.Children.Clear();
        if (_pages <= 1) return;
        for (int i = 0; i < _pages; i++)
        {
            int p = i;
            var dot = new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(4), Margin = new Thickness(5), Cursor = Cursors.Hand, Background = Brushes.White };
            var hit = new Border { Child = dot, Background = Brushes.Transparent, Padding = new Thickness(2) };
            hit.MouseLeftButtonUp += (_, e) => { e.Handled = true; GoTo(p, true); };
            _dots.Children.Add(hit);
        }
        UpdateDots();
    }

    void UpdateDots()
    {
        for (int i = 0; i < _dots.Children.Count; i++)
            ((Border)((Border)_dots.Children[i]).Child).Opacity = i == _page ? 0.95 : 0.35;
    }

    void GoTo(int page, bool animate)
    {
        _page = Math.Clamp(page, 0, _pages - 1);
        double to = -_page * Width;
        if (animate)
        {
            var a = new DoubleAnimation(to, TimeSpan.FromMilliseconds(260)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
            Timeline.SetDesiredFrameRate(a, 60);
            _stripX.BeginAnimation(TranslateTransform.XProperty, a);
        }
        else { _stripX.BeginAnimation(TranslateTransform.XProperty, null); _stripX.X = to; }
        UpdateDots();
    }

    // ------------------------------------------------------------------ input
    void OnKey(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                if (_editing) SetEditing(false);
                else if (_search.Text.Length > 0) _search.Text = ""; else if (!_home) Dismiss();
                e.Handled = true; break;
            case Key.Enter:
                if (_selected >= 0 && _selected < _shown.Count) LaunchApp(_shown[_selected]);
                e.Handled = true; break;
            case Key.Left: Move(-1); e.Handled = true; break;
            case Key.Right: Move(1); e.Handled = true; break;
            case Key.Up: Move(-_cols); e.Handled = true; break;
            case Key.Down: Move(_cols); e.Handled = true; break;
            case Key.PageDown: GoTo(_page + 1, true); e.Handled = true; break;
            case Key.PageUp: GoTo(_page - 1, true); e.Handled = true; break;
        }
    }

    void Move(int delta)
    {
        if (_shown.Count == 0) return;
        if (_selected < 0) { Select(_page * PerPage); return; }
        Select(Math.Clamp(_selected + delta, 0, _shown.Count - 1));
    }

    void Select(int index)
    {
        if (_selected >= 0 && _selected < _tiles.Count) _tiles[_selected].Background = Brushes.Transparent;
        _selected = index;
        if (index < 0 || index >= _tiles.Count) return;
        _tiles[index].Background = new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF));
        int page = index / PerPage;
        if (page != _page) GoTo(page, true);
    }

    static Border? TileFrom(object src)
    {
        for (var d = src as DependencyObject; d != null; d = VisualTreeHelper.GetParent(d))
            if (d is Border b && b.Tag is int) return b;
        return null;
    }

    void LaunchApp(CatalogApp app)
    {
        if (_home) { Shell.Current?.NotifyLaunch(app); AppCatalog.Launch(app.Launch); return; }
        Dismiss(() => { Shell.Current?.NotifyLaunch(app); AppCatalog.Launch(app.Launch); });
    }

    Point _dragStart;
    bool _dragging, _swiped, _pressed;

    /// <summary>Home screen: never rise above app windows, whatever is clicked.</summary>
    static IntPtr KeepAtBottom(IntPtr hwnd, int msg, IntPtr w, IntPtr l, ref bool handled)
    {
        const int WM_WINDOWPOSCHANGING = 0x0046;
        if (msg == WM_WINDOWPOSCHANGING)
        {
            var pos = System.Runtime.InteropServices.Marshal.PtrToStructure<WINDOWPOS>(l);
            if ((pos.flags & 0x4 /*SWP_NOZORDER*/) == 0) { pos.hwndInsertAfter = Native.HWND_BOTTOM; System.Runtime.InteropServices.Marshal.StructureToPtr(pos, l, false); }
        }
        return IntPtr.Zero;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct WINDOWPOS { public IntPtr hwnd, hwndInsertAfter; public int x, y, cx, cy; public uint flags; }

    /// <summary>Close the home screen when tablet mode ends.</summary>
    public void CloseHome() { _closing = true; Close(); }

    bool _menuOpen;

    void ShowMenu(CatalogApp app, FrameworkElement target)
    {
        var pins = Settings.Current.Pinned ??= new List<DockItem>();
        bool pinned = pins.Any(p => p.Launch.Equals(app.Launch, StringComparison.OrdinalIgnoreCase)
                                  || (app.ExePath != null && app.ExePath.Equals(p.ExePath, StringComparison.OrdinalIgnoreCase))
                                  || (app.IsStore && app.Id.Equals(p.Aumid, StringComparison.OrdinalIgnoreCase)));
        var items = new List<object>
        {
            Ui.Item("Open", () => LaunchApp(app)),
            Ui.Sep(),
            Ui.Item(pinned ? "Remove from Dock" : "Keep in Dock", () =>
            {
                if (pinned) pins.RemoveAll(p => p.Launch.Equals(app.Launch, StringComparison.OrdinalIgnoreCase)
                                            || (app.ExePath != null && app.ExePath.Equals(p.ExePath, StringComparison.OrdinalIgnoreCase))
                                            || (app.IsStore && app.Id.Equals(p.Aumid, StringComparison.OrdinalIgnoreCase)));
                else pins.Add(new DockItem { Name = app.Name, Launch = app.Launch, ExePath = app.ExePath, Aumid = app.IsStore ? app.Id : null });
                Settings.Commit();
            }),
        };
        if (!string.IsNullOrEmpty(app.ExePath) && File.Exists(app.ExePath))
            items.Add(Ui.Item("Show in File Explorer", () => Dismiss(() => AppCatalog.Reveal(app.ExePath!))));
        items.Add(Ui.Sep());
        items.Add(Ui.Item("Uninstall…", () => Dismiss(() => AppCatalog.Open("ms-settings:appsfeatures"))));
        var menu = Ui.Menu(items);
        _menuOpen = true;
        menu.Closed += (_, _) => { _menuOpen = false; if (!IsActive && !_closing) Activate(); };
        Ui.ShowMenu(menu, target, PlacementMode.MousePoint, 0, 0);
    }

    // ------------------------------------------------------------------ jiggle: click and hold, drag to rearrange (like macOS)
    bool _editing;
    int _pressIdx = -1;
    Image? _ghost;
    Canvas _ghostLayer = null!;
    DispatcherTimer _hold = null!;
    long _edgeSince;
    static readonly Random Rng = new();

    void HoldFired()
    {
        _hold.Stop();
        if (!_pressed || _dragging) return;
        _swiped = true; // this press doesn't launch anything
        SetEditing(true);
    }

    void SetEditing(bool on)
    {
        if (_editing == on) return;
        _editing = on;
        foreach (var t in _tiles)
            if (t.Child is StackPanel { Children.Count: > 0 } st && st.Children[0] is Image img) Wiggle(img, on);
    }

    static void Wiggle(Image img, bool on)
    {
        if (img.RenderTransform is not RotateTransform r) return;
        if (!on) { r.BeginAnimation(RotateTransform.AngleProperty, null); r.Angle = 0; return; }
        var a = new DoubleAnimation(-2, 2, TimeSpan.FromMilliseconds(125 + Rng.Next(30)))
        {
            AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, BeginTime = TimeSpan.FromMilliseconds(Rng.Next(120)),
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        };
        Timeline.SetDesiredFrameRate(a, 30);
        r.BeginAnimation(RotateTransform.AngleProperty, a);
    }

    void StartGhost()
    {
        if (_pressIdx < 0 || _pressIdx >= _tiles.Count) return;
        var tile = _tiles[_pressIdx];
        var src = (tile.Child as StackPanel)?.Children[0] is Image i ? i.Source : null;
        _ghost = new Image { Source = src, Width = IconSize * 1.12, Height = IconSize * 1.12, Opacity = 0.92 };
        _ghostLayer.Children.Add(_ghost);
        tile.Opacity = 0.25;
        CaptureMouse();
    }

    void MoveGhost(Point p)
    {
        if (_ghost == null) return;
        Canvas.SetLeft(_ghost, p.X - _ghost.Width / 2); Canvas.SetTop(_ghost, p.Y - _ghost.Height / 2);
        // hold at the left/right edge to flip pages, like macOS
        bool edge = p.X < 40 || p.X > Width - 40;
        if (!edge) { _edgeSince = 0; return; }
        if (_edgeSince == 0) { _edgeSince = Environment.TickCount64; return; }
        if (Environment.TickCount64 - _edgeSince > 650) { _edgeSince = 0; GoTo(_page + (p.X < 40 ? -1 : 1), true); }
    }

    void DropGhost(Point p)
    {
        if (IsMouseCaptured) ReleaseMouseCapture();
        _ghostLayer.Children.Clear(); _ghost = null;
        if (_pressIdx < 0 || _pressIdx >= _shown.Count || _search.Text.Length > 0) { Build(); return; }
        // the cell under the pointer on the page now showing
        double pageLeft = (Width - _cols * Cell) / 2, pageTop = _home ? 48 + (_pageH - _rows * RowH) / 2 : 110;
        int col = Math.Clamp((int)((p.X - pageLeft) / Cell), 0, _cols - 1), row = Math.Clamp((int)((p.Y - pageTop) / RowH), 0, _rows - 1);
        int target = Math.Clamp(_page * PerPage + row * _cols + col, 0, _all.Count - 1);
        var app = _shown[_pressIdx];
        _all.Remove(app);
        _all.Insert(Math.Min(target, _all.Count), app);
        Settings.Current.LaunchpadOrder = _all.Select(a => a.Id).ToList();
        Settings.Commit();
        int keep = _page;
        Filter();
        GoTo(keep, false);
    }
}
