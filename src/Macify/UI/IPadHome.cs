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
/// The iPadOS home screen for tablet mode, modelled on iPadOS 17/18:
/// Home Screen pages hold only the apps you keep there (plus Calendar and Battery widgets on page one);
/// App Library is the page after the last one (and the Dock's App Library icon): every app sorted into
/// category boxes, with a search field. Touch and hold to jiggle: remove (−), drag to rearrange, Done.
/// Swipe down on the Home Screen for Search. Lives behind every window and never takes focus unless you type.
/// </summary>
public sealed class IPadHomeWindow : Window
{
    const double TopBar = 48, BottomBar = 140;

    static readonly SolidColorBrush White = Frozen(Colors.White);
    static readonly SolidColorBrush BoxBg = Frozen(Color.FromArgb(0x47, 0xFF, 0xFF, 0xFF));
    static readonly SolidColorBrush BoxBorder = Frozen(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF));
    static SolidColorBrush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    readonly Grid _root;
    readonly Canvas _viewport = new() { ClipToBounds = true, Background = Brushes.Transparent };
    readonly StackPanel _strip = new() { Orientation = Orientation.Horizontal };
    readonly TranslateTransform _stripX = new();
    readonly StackPanel _dots = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 12, 0, 0) };
    readonly Grid _overlay = new() { Visibility = Visibility.Collapsed };
    readonly Button _done;

    // App Library
    TextBox _search = null!;
    TextBlock _searchHint = null!;
    ScrollViewer _libScroll = null!;
    Panel _libBoxes = null!, _libList = null!;

    List<CatalogApp> _all = new();
    List<CatalogApp> _homeApps = new();
    int _cols, _rows, _homePages, _page;
    double _cellW, _cellH, _icon, _pageH;
    bool _closing, _editing, _typing;
    readonly List<Tile> _tiles = new();

    sealed class Tile
    {
        public CatalogApp App = null!;
        public int Index;               // in _homeApps
        public FrameworkElement Root = null!;
        public Canvas Page = null!;
        public Point Pos;
        public FrameworkElement? Minus;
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
        Stylus.SetIsPressAndHoldEnabled(this, false); // our own touch-and-hold, not Windows' right-click circle
        Stylus.SetIsFlicksEnabled(this, false);

        _root = new Grid();
        _root.SetResourceReference(TextElement.FontFamilyProperty, "MacFont");
        var wall = new Image { Stretch = Stretch.UniformToFill, Source = Wallpaper() };
        RenderOptions.SetBitmapScalingMode(wall, BitmapScalingMode.LowQuality);
        _root.Children.Add(wall);
        _root.Children.Add(new Border { Background = Frozen(Color.FromArgb(0x14, 0, 0, 0)) });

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
        _root.Children.Add(content);

        // jiggle mode: Done, top right, like iPadOS
        var doneText = Ui.Text("Done", 15, FontWeights.SemiBold); doneText.Foreground = Brushes.Black;
        _done = Ui.Plain(new Border { Child = doneText, Background = Frozen(Color.FromArgb(0xE6, 0xF2, 0xF2, 0xF7)), CornerRadius = new CornerRadius(16), Padding = new Thickness(18, 7, 18, 7) }, () => SetEditing(false));
        _done.HorizontalAlignment = HorizontalAlignment.Right; _done.VerticalAlignment = VerticalAlignment.Top;
        _done.Margin = new Thickness(0, TopBar + 4, 28, 0); _done.Visibility = Visibility.Collapsed;
        _root.Children.Add(_done);
        _root.Children.Add(_overlay);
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
        MouseRightButtonUp += (_, e) => { if (!_editing && OnHomePage) { e.Handled = true; SetEditing(true); } };
        MouseWheel += OnWheel;
        // two-finger sideways swipe on a touchpad drags the pages (vertical stays for App Library scrolling)
        new WheelPager(this, () => _page, () => LibraryPage + 1,
            off => { _stripX.BeginAnimation(TranslateTransform.XProperty, null); _stripX.X = -_page * Width - off; },
            p => GoTo(p, true), () => _overlay.Visibility != Visibility.Visible && _mode == "", vertical: false);
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            if (_overlay.Visibility == Visibility.Visible) CloseOverlay();
            else if (_search.Text.Length > 0) _search.Text = "";
            else if (_editing) SetEditing(false);
            else StopTyping();
            e.Handled = true;
        };
        Closed += (_, _) => AppCatalog.Loaded -= OnCatalog;
        _long = new DispatcherTimer(TimeSpan.FromMilliseconds(520), DispatcherPriority.Input, (_, _) => LongPress(), Dispatcher) { IsEnabled = false };
    }

    bool OnHomePage => _page < _homePages;
    int LibraryPage => _homePages;

    // ------------------------------------------------------------------ open / layout
    void Open()
    {
        var (b, _, scale) = Native.PrimaryMonitor();
        Left = b.Left / scale; Top = b.Top / scale; Width = b.Width / scale; Height = b.Height / scale;
        _pageH = Height - TopBar - BottomBar;
        _viewport.Width = Width; _viewport.Height = _pageH;
        bool portrait = Height > Width;
        // iPadOS grid: 6 x 5 in landscape, 5 x 6 in portrait (fewer rows on short screens)
        _cols = portrait ? 5 : 6;
        _rows = portrait ? 6 : 5;
        while (_rows > 3 && _pageH / _rows < 104) _rows--;
        double marginX = Width * (portrait ? 0.06 : 0.08);
        _cellW = (Width - marginX * 2) / _cols;
        _cellH = _pageH / _rows;
        _icon = Math.Floor(Math.Clamp(Math.Min(_cellW * 0.56, _cellH * 0.6), 56, 92));

        AppCatalog.Loaded += OnCatalog;
        if (AppCatalog.IsLoaded) Load(); else { Build(); _ = AppCatalog.RefreshAsync(); }

        Show();
        Native.SetWindowPos(new WindowInteropHelper(this).Handle, Native.HWND_BOTTOM, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
    }

    void OnCatalog() { if (!_closing) Load(); }

    static readonly string[] Junk = { "uninstall", "readme", "read me", "release notes", "documentation", "website", "help", "license", "changelog", "manual" };

    void Load()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        _all = AppCatalog.Apps
            .Where(a => !string.IsNullOrWhiteSpace(a.Name) && !Junk.Any(j => a.Name.Contains(j, StringComparison.OrdinalIgnoreCase)))
            .Where(a => !a.Id.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            .OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .Where(a => seen.Add(a.Name))
            .ToList();
        var s = Settings.Current;
        if (s.HomeApps == null) { s.HomeApps = DefaultHome(); Settings.Commit(); }
        var byId = _all.ToDictionary(a => a.Id, StringComparer.OrdinalIgnoreCase);
        _homeApps = s.HomeApps.Select(id => byId.TryGetValue(id, out var a) ? a : null).Where(a => a != null).Select(a => a!).ToList();
        Build();
    }

    /// <summary>First run: the everyday apps you'd expect on an iPad's first page (not the ones already in the Dock).</summary>
    List<string> DefaultHome()
    {
        string[] wanted =
        {
            "Photos", "Camera", "Mail", "Outlook", "Calendar", "Clock", "Calculator", "Notepad", "Sticky Notes", "Weather", "Maps",
            "Microsoft Store", "Media Player", "Spotify", "WhatsApp", "Telegram", "Discord", "Word", "Excel", "PowerPoint", "OneNote",
            "Microsoft Teams", "Paint", "Snipping Tool", "Clipchamp", "Visual Studio Code", "Microsoft Edge", "Google Chrome", "Firefox",
            "File Explorer", "Settings", "Terminal",
        };
        var pins = Settings.Current.Pinned ?? new List<DockItem>();
        bool InDock(CatalogApp a) => pins.Any(p => p.Launch.Equals(a.Launch, StringComparison.OrdinalIgnoreCase)
            || (a.ExePath != null && a.ExePath.Equals(p.ExePath, StringComparison.OrdinalIgnoreCase))
            || (a.IsStore && a.Id.Equals(p.Aumid, StringComparison.OrdinalIgnoreCase)));
        var list = new List<string>();
        foreach (var n in wanted)
        {
            var a = _all.FirstOrDefault(x => x.Name.Equals(n, StringComparison.OrdinalIgnoreCase))
                 ?? _all.FirstOrDefault(x => x.Name.StartsWith(n + " ", StringComparison.OrdinalIgnoreCase));
            if (a != null && !InDock(a) && !list.Contains(a.Id)) list.Add(a.Id);
            if (list.Count >= 20) break;
        }
        return list;
    }

    /// <summary>Cells page one gives to the two small widgets: a column on the left in landscape, a row on top in portrait.</summary>
    bool WidgetCell(int page, int col, int row) =>
        page == 0 && (Height > Width ? row < 2 && col < 4 : col < 2 && row < 4 && _rows >= 4);

    List<(int page, int col, int row)> Slots(int count)
    {
        var slots = new List<(int, int, int)>();
        for (int p = 0; slots.Count < count; p++)
            for (int r = 0; r < _rows && slots.Count < count; r++)
                for (int c = 0; c < _cols && slots.Count < count; c++)
                    if (!WidgetCell(p, c, r)) slots.Add((p, c, r));
        return slots;
    }

    Point CellPos(int col, int row) => new(Width * (Height > Width ? 0.06 : 0.08) + col * _cellW, row * _cellH);

    void Build()
    {
        _strip.Children.Clear();
        _tiles.Clear();
        var slots = Slots(_homeApps.Count);
        _homePages = Math.Max(1, slots.Count == 0 ? 1 : slots[^1].page + 1);
        var pages = new List<Canvas>();
        for (int p = 0; p < _homePages; p++)
        {
            var c = new Canvas { Width = Width, Height = _pageH, Background = Brushes.Transparent };
            pages.Add(c); _strip.Children.Add(c);
        }
        AddWidgets(pages[0]);
        for (int i = 0; i < _homeApps.Count; i++)
        {
            var (p, col, row) = slots[i];
            var t = MakeTile(_homeApps[i], i, pages[p]);
            t.Pos = CellPos(col, row);
            Canvas.SetLeft(t.Root, t.Pos.X); Canvas.SetTop(t.Root, t.Pos.Y);
            pages[p].Children.Add(t.Root);
            _tiles.Add(t);
        }
        _strip.Children.Add(BuildLibrary());
        if (_editing) foreach (var t in _tiles) StartWiggle(t);
        _page = Math.Min(_page, LibraryPage);
        BuildDots();
        GoTo(_page, false);
    }

    // ------------------------------------------------------------------ icons
    Tile MakeTile(CatalogApp app, int index, Canvas page)
    {
        var t = new Tile { App = app, Index = index, Page = page };
        var img = AppIcon(app, _icon, index < _cols * _rows);
        img.RenderTransform = t.Wiggle; img.RenderTransformOrigin = new Point(0.5, 0.5);
        var label = Label(app.Name, _cellW - 12);
        var stack = new StackPanel { Width = _cellW, HorizontalAlignment = HorizontalAlignment.Center };
        var iconHost = new Grid { Width = _icon + 16, Height = _icon + 12, HorizontalAlignment = HorizontalAlignment.Center };
        img.HorizontalAlignment = HorizontalAlignment.Center; img.VerticalAlignment = VerticalAlignment.Bottom;
        iconHost.Children.Add(img);
        // jiggle-mode "−" badge
        var minus = new Border
        {
            Width = 24, Height = 24, CornerRadius = new CornerRadius(12), Background = Frozen(Color.FromArgb(0xE6, 0x6E, 0x6E, 0x73)),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Visibility = Visibility.Collapsed,
            Child = new Border { Width = 11, Height = 2.4, Background = White, CornerRadius = new CornerRadius(1.2), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
            Cursor = Cursors.Hand,
        };
        minus.MouseLeftButtonUp += (_, e) => { e.Handled = true; if (!_suppressTap) RemoveFromHome(app); };
        iconHost.Children.Add(minus);
        t.Minus = minus;
        stack.Children.Add(iconHost);
        stack.Children.Add(label);
        var root = new Border { Child = stack, Background = Brushes.Transparent, Height = _cellH, Padding = new Thickness(0, Math.Max(0, (_cellH - _icon - 40) / 2), 0, 0), Tag = t };
        root.MouseLeftButtonUp += (_, e) => { if (_suppressTap || _editing) return; e.Handled = true; Launch(app, img); };
        root.MouseRightButtonUp += (_, e) => { e.Handled = true; if (!_editing) IconMenu(app, root, home: true); };
        t.Root = root;
        return t;
    }

    Image AppIcon(CatalogApp app, double size, bool soon)
    {
        var img = new Image { Width = size, Height = size };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
        Dispatcher.BeginInvoke(() =>
        {
            if (_closing || img.Source != null) return;
            var raw = IconLoader.Get(app.Launch, 128) ?? (app.ExePath != null ? IconLoader.Get(app.ExePath, 128) : null);
            img.Source = Settings.Current.MacIcons ? IconStyler.Style(raw, 128) : raw;
        }, soon ? DispatcherPriority.Background : DispatcherPriority.ApplicationIdle);
        return img;
    }

    static TextBlock Label(string text, double maxW, double size = 12.5)
    {
        var l = Ui.Text(text, size, FontWeights.Medium);
        l.Foreground = White;
        l.TextTrimming = TextTrimming.CharacterEllipsis;
        l.TextAlignment = TextAlignment.Center;
        l.MaxWidth = maxW;
        l.HorizontalAlignment = HorizontalAlignment.Center;
        l.Margin = new Thickness(0, 5, 0, 0);
        l.Effect = new DropShadowEffect { BlurRadius = 4, ShadowDepth = 0.5, Opacity = 0.5, RenderingBias = RenderingBias.Performance };
        return l;
    }

    void Launch(CatalogApp app, FrameworkElement icon)
    {
        // a quick zoom on the tapped icon, then the app opens full screen
        var st = new ScaleTransform(1, 1);
        icon.RenderTransformOrigin = new Point(0.5, 0.5);
        var old = icon.RenderTransform;
        icon.RenderTransform = st;
        var a = new DoubleAnimation(0.86, TimeSpan.FromMilliseconds(90)) { AutoReverse = true };
        a.Completed += (_, _) => icon.RenderTransform = old;
        st.BeginAnimation(ScaleTransform.ScaleXProperty, a);
        st.BeginAnimation(ScaleTransform.ScaleYProperty, a);
        StopTyping();
        var recent = Settings.Current.RecentApps ??= new List<string>();
        recent.Remove(app.Id); recent.Insert(0, app.Id);
        if (recent.Count > 12) recent.RemoveRange(12, recent.Count - 12);
        Settings.Commit();
        Shell.Current?.NotifyLaunch(app);
        AppCatalog.Launch(app.Launch);
    }

    // ------------------------------------------------------------------ widgets (page one)
    void AddWidgets(Canvas page)
    {
        bool portrait = Height > Width;
        if (!portrait && _rows < 4) return;
        double pad = 14;
        double w = _cellW * 2 - pad * 2, h = _cellH * 2 - pad * 2;
        double side = Math.Min(w, h);
        var cal = CalendarWidget(side);
        var bat = BatteryWidget(side);
        var p0 = CellPos(0, 0);
        var p1 = portrait ? CellPos(2, 0) : CellPos(0, 2);
        Place(cal, p0); Place(bat, p1);
        void Place(FrameworkElement e, Point p)
        {
            Canvas.SetLeft(e, p.X + (_cellW * 2 - side) / 2); Canvas.SetTop(e, p.Y + (_cellH * 2 - side) / 2);
            page.Children.Add(e);
        }
    }

    static FrameworkElement CalendarWidget(double side)
    {
        var now = DateTime.Now;
        var stack = new StackPanel { Margin = new Thickness(side * 0.11) };
        var day = Ui.Text(now.ToString("dddd").ToUpperInvariant(), side * 0.075, FontWeights.SemiBold);
        day.Foreground = Frozen(Color.FromRgb(0xFF, 0x3B, 0x30));
        var num = Ui.Text(now.Day.ToString(), side * 0.30, FontWeights.Light);
        num.Foreground = Brushes.Black; num.Margin = new Thickness(-2, -side * 0.02, 0, 0);
        var none = Ui.Text("No more events today", side * 0.07, FontWeights.Medium);
        none.Foreground = Frozen(Color.FromRgb(0x8E, 0x8E, 0x93)); none.TextWrapping = TextWrapping.Wrap; none.Margin = new Thickness(0, side * 0.04, 0, 0);
        stack.Children.Add(day); stack.Children.Add(num); stack.Children.Add(none);
        var w = new Border
        {
            Width = side, Height = side, CornerRadius = new CornerRadius(side * 0.14), Background = White, Child = stack, Cursor = Cursors.Hand,
            Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 2, Opacity = 0.22, RenderingBias = RenderingBias.Performance },
        };
        w.MouseLeftButtonUp += (_, _) => AppCatalog.Open("outlookcal:");
        // keep the date right after midnight
        var t = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        t.Tick += (_, _) => { var n = DateTime.Now; day.Text = n.ToString("dddd").ToUpperInvariant(); num.Text = n.Day.ToString(); };
        w.Loaded += (_, _) => t.Start(); w.Unloaded += (_, _) => t.Stop();
        return w;
    }

    static FrameworkElement BatteryWidget(double side)
    {
        double ring = side * 0.46;
        var track = new Ellipse(ring, Frozen(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)));
        var arc = new System.Windows.Shapes.Path { Stroke = Frozen(Color.FromRgb(0x34, 0xC7, 0x59)), StrokeThickness = ring * 0.11, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
        var pct = Ui.Text("", side * 0.13, FontWeights.SemiBold); pct.Foreground = White;
        var device = Ui.Text("This PC", side * 0.075, FontWeights.Medium); device.Foreground = Frozen(Color.FromArgb(0xB0, 0xFF, 0xFF, 0xFF));
        var ringGrid = new Grid { Width = ring, Height = ring, HorizontalAlignment = HorizontalAlignment.Center };
        ringGrid.Children.Add(track.Shape); ringGrid.Children.Add(arc);
        var bolt = Ui.Text("⚡", ring * 0.3); bolt.Foreground = White; bolt.HorizontalAlignment = HorizontalAlignment.Center; bolt.VerticalAlignment = VerticalAlignment.Center;
        ringGrid.Children.Add(bolt);
        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        stack.Children.Add(ringGrid);
        pct.HorizontalAlignment = HorizontalAlignment.Center; pct.Margin = new Thickness(0, side * 0.05, 0, 0);
        device.HorizontalAlignment = HorizontalAlignment.Center;
        stack.Children.Add(pct); stack.Children.Add(device);
        var w = new Border
        {
            Width = side, Height = side, CornerRadius = new CornerRadius(side * 0.14), Child = stack,
            Background = Frozen(Color.FromArgb(0xB8, 0x1C, 0x1C, 0x1E)),
            Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 2, Opacity = 0.22, RenderingBias = RenderingBias.Performance },
        };
        void Update()
        {
            var (p, charging, _) = Battery.Get();
            bolt.Visibility = charging ? Visibility.Visible : Visibility.Hidden;
            if (p < 0) { pct.Text = "Plugged in"; pct.FontSize = side * 0.09; arc.Data = Arc(ring, ring * 0.11, 1); return; }
            pct.Text = p + "%";
            arc.Stroke = p <= 20 && !charging ? Frozen(Color.FromRgb(0xFF, 0x3B, 0x30)) : Frozen(Color.FromRgb(0x34, 0xC7, 0x59));
            arc.Data = Arc(ring, ring * 0.11, p / 100.0);
        }
        Update();
        var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        t.Tick += (_, _) => Update();
        w.Loaded += (_, _) => t.Start(); w.Unloaded += (_, _) => t.Stop();
        return w;
    }

    sealed class Ellipse
    {
        public readonly System.Windows.Shapes.Ellipse Shape;
        public Ellipse(double size, Brush stroke) => Shape = new System.Windows.Shapes.Ellipse { Width = size, Height = size, Stroke = stroke, StrokeThickness = size * 0.11, Margin = new Thickness(0) };
    }

    static Geometry Arc(double size, double thick, double frac)
    {
        frac = Math.Clamp(frac, 0.001, 0.999);
        double r = (size - thick) / 2, c = size / 2;
        double a = frac * 2 * Math.PI;
        var start = new Point(c, c - r);
        var end = new Point(c + r * Math.Sin(a), c - r * Math.Cos(a));
        var fig = new PathFigure { StartPoint = start, IsClosed = false };
        fig.Segments.Add(new ArcSegment(end, new Size(r, r), 0, frac > 0.5, SweepDirection.Clockwise, true));
        var g = new PathGeometry(); g.Figures.Add(fig); g.Freeze();
        return g;
    }

    // ------------------------------------------------------------------ App Library
    static readonly (string name, string[] words)[] Categories =
    {
        ("Social", new[] { "whatsapp", "telegram", "discord", "messenger", "instagram", "facebook", "twitter", " x ", "signal", "skype", "snapchat", "tiktok", "linkedin", "wechat", "phone link", "slack", "zoom", "teams", "threads" }),
        ("Productivity & Finance", new[] { "word", "excel", "powerpoint", "outlook", "onenote", "notion", "office", "acrobat", "pdf", "calendar", "mail", "to do", "todo", "notepad", "sticky", "trello", "obsidian", "evernote", "quickbooks", "access", "publisher", "project", "visio", "onedrive", "dropbox", "google drive", "wps", "libreoffice", "notes" }),
        ("Creativity", new[] { "photoshop", "illustrator", "premiere", "after effects", "lightroom", "figma", "blender", "paint", "canva", "capcut", "davinci", "obs", "audacity", "gimp", "inkscape", "clipchamp", "krita", "affinity", "photos", "camera", "snipping", "audition", "indesign", "media encoder", "fl studio", "ableton", "sound recorder", "cinema 4d", "sketchup", "autocad" }),
        ("Entertainment", new[] { "spotify", "netflix", "vlc", "media player", "movies", "music", "prime video", "disney", "youtube", "apple tv", "itunes", "twitch", "plex", "groove", "hulu", "audible", "deezer", "tidal" }),
        ("Games", new[] { "steam", "epic games", "xbox", "game", "minecraft", "roblox", "battle.net", "ea app", "ubisoft", "gog", "riot", "valorant", "league of legends", "solitaire", "fortnite", "playnite" }),
        ("Information & Reading", new[] { "news", "weather", "maps", "kindle", "books", "reader", "wikipedia", "feedly", "get started", "tips" }),
        ("Developer Tools", new[] { "visual studio", "vs code", "code", "git", "terminal", "powershell", "python", "node", "android studio", "intellij", "pycharm", "webstorm", "rider", "docker", "postman", "wsl", "ubuntu", "command prompt", "sql", "unity", "unreal", "anaconda", "jupyter", "cmake", "developer", "debug", "sdk", "putty", "winscp", "filezilla", "github", "sublime", "notepad++", "cursor" }),
        ("Utilities", new[] { "settings", "calculator", "explorer", "control panel", "task manager", "clock", "alarm", "cleanup", "defragment", "7-zip", "winrar", "edge", "chrome", "firefox", "brave", "opera", "vivaldi", "store", "remote desktop", "magnifier", "character map", "registry", "system", "disk", "device", "security", "backup", "recovery", "print", "scan", "bluetooth", "vpn", "password", "keyboard", "narrator", "on-screen", "voice", "recorder", "quick assist", "windows", "administrative", "services", "event viewer", "performance", "resource monitor", "odbc", "iscsi", "component" }),
    };

    static string CategoryOf(CatalogApp a)
    {
        string n = " " + a.Name.ToLowerInvariant() + " ";
        string exe = (a.ExePath ?? "").ToLowerInvariant();
        foreach (var (name, words) in Categories)
            foreach (var w in words)
                if (n.Contains(w.StartsWith(' ') ? w : w, StringComparison.Ordinal) || (w.Length > 3 && exe.Contains(w.Trim(), StringComparison.Ordinal)))
                    return name;
        return "Other";
    }

    FrameworkElement BuildLibrary()
    {
        var page = new Grid { Width = Width, Height = _pageH, Background = Brushes.Transparent };
        page.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        page.RowDefinitions.Add(new RowDefinition());

        // search field
        double searchW = Math.Min(Width * 0.62, 640);
        var box = new Grid { Width = searchW, Height = 44, Margin = new Thickness(0, 6, 0, 14), HorizontalAlignment = HorizontalAlignment.Center };
        box.Children.Add(new Border { CornerRadius = new CornerRadius(14), Background = Frozen(Color.FromArgb(0x55, 0x30, 0x30, 0x36)), BorderBrush = BoxBorder, BorderThickness = new Thickness(0.6) });
        var mag = Ui.Text("⌕", 19); mag.Foreground = Frozen(Color.FromArgb(0xC0, 0xFF, 0xFF, 0xFF)); mag.Margin = new Thickness(14, 0, 0, 2); mag.VerticalAlignment = VerticalAlignment.Center;
        box.Children.Add(mag);
        _searchHint = Ui.Text("App Library", 17); _searchHint.Foreground = Frozen(Color.FromArgb(0xB0, 0xFF, 0xFF, 0xFF));
        _searchHint.Margin = new Thickness(40, 0, 0, 1); _searchHint.VerticalAlignment = VerticalAlignment.Center; _searchHint.IsHitTestVisible = false;
        box.Children.Add(_searchHint);
        _search = new TextBox
        {
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), Foreground = White, CaretBrush = White, FontSize = 17,
            Margin = new Thickness(37, 0, 12, 0), VerticalContentAlignment = VerticalAlignment.Center, FocusVisualStyle = null,
        };
        _search.SetResourceReference(TextElement.FontFamilyProperty, "MacFont");
        _search.PreviewMouseLeftButtonUp += (_, _) => { if (!_moved) StartTyping(); };
        _search.TextChanged += (_, _) => { _searchHint.Visibility = _search.Text.Length == 0 ? Visibility.Visible : Visibility.Hidden; ShowSearch(); };
        box.Children.Add(_search);
        page.Children.Add(box);

        // category boxes, or the alphabetical list while searching
        bool portrait = Height > Width;
        int perRow = portrait ? 3 : 4;
        double gap = portrait ? 26 : 30;
        double side = Math.Floor(Math.Min(250, (Math.Min(Width * 0.86, perRow * 270) - gap * (perRow - 1)) / perRow));
        var boxes = new WrapPanel { Width = perRow * (side + gap), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(gap / 2, 0, 0, 30) };
        foreach (var (name, apps) in Groups())
            boxes.Children.Add(CategoryBox(name, apps, side, gap));
        _libBoxes = boxes;
        _libList = new StackPanel { Width = searchW, HorizontalAlignment = HorizontalAlignment.Center, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 30) };
        var both = new Grid();
        both.Children.Add(boxes); both.Children.Add(_libList);
        _libScroll = new ScrollViewer { Content = both, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, PanningMode = PanningMode.VerticalOnly, Focusable = false };
        Grid.SetRow(_libScroll, 1);
        page.Children.Add(_libScroll);
        return page;
    }

    List<(string name, List<CatalogApp> apps)> Groups()
    {
        var groups = new List<(string, List<CatalogApp>)>();
        var byId = _all.ToDictionary(a => a.Id, StringComparer.OrdinalIgnoreCase);
        // Suggestions: what you open most recently (falls back to your Dock and Home Screen)
        var sugg = (Settings.Current.RecentApps ?? new List<string>()).Select(id => byId.TryGetValue(id, out var a) ? a : null).Where(a => a != null).Select(a => a!).ToList();
        foreach (var a in _homeApps) { if (sugg.Count >= 4) break; if (!sugg.Contains(a)) sugg.Add(a); }
        if (sugg.Count > 0) groups.Add(("Suggestions", sugg.Take(4).ToList()));
        // Recently Added: desktop apps installed in the last two months
        var added = _all.Where(a => a.ExePath != null).Select(a => (a, t: SafeCreated(a.ExePath!))).Where(x => x.t > DateTime.Now.AddDays(-60))
            .OrderByDescending(x => x.t).Select(x => x.a).Take(12).ToList();
        if (added.Count > 0) groups.Add(("Recently Added", added));
        var cats = _all.GroupBy(CategoryOf).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var (name, _) in Categories.OrderByDescending(c => cats.TryGetValue(c.name, out var l) ? l.Count : 0))
            if (cats.TryGetValue(name, out var l)) groups.Add((name, l));
        if (cats.TryGetValue("Other", out var other)) groups.Add(("Other", other));
        return groups;
    }

    static DateTime SafeCreated(string path) { try { return File.Exists(path) ? File.GetCreationTime(path) : DateTime.MinValue; } catch { return DateTime.MinValue; } }

    FrameworkElement CategoryBox(string name, List<CatalogApp> apps, double side, double gap)
    {
        double pad = side * 0.1, inner = side - pad * 2, cell = inner / 2, big = Math.Floor(cell * 0.78);
        var grid = new UniformGrid { Columns = 2, Rows = 2, Width = inner, Height = inner };
        bool cluster = apps.Count > 4;
        int bigCount = cluster ? 3 : Math.Min(4, apps.Count);
        for (int i = 0; i < bigCount; i++)
        {
            var app = apps[i];
            var img = AppIcon(app, big, false);
            var host = new Border { Child = img, Background = Brushes.Transparent, Cursor = Cursors.Hand };
            host.MouseLeftButtonUp += (_, e) => { if (_suppressTap) return; e.Handled = true; Launch(app, img); };
            host.MouseRightButtonUp += (_, e) => { e.Handled = true; IconMenu(app, host, home: false); };
            grid.Children.Add(host);
        }
        if (cluster)
        {
            // the small 2×2 cluster: tap to see the whole category
            double small = Math.Floor(big * 0.42);
            var mini = new UniformGrid { Columns = 2, Rows = 2, Width = big, Height = big };
            foreach (var app in apps.Skip(3).Take(4)) mini.Children.Add(AppIcon(app, small, false));
            var host = new Border { Child = mini, Background = Brushes.Transparent, Cursor = Cursors.Hand };
            host.MouseLeftButtonUp += (_, e) => { if (_suppressTap) return; e.Handled = true; ShowCategory(name, apps); };
            grid.Children.Add(host);
        }
        var card = new Border
        {
            Width = side, Height = side, CornerRadius = new CornerRadius(side * 0.13), Background = BoxBg, BorderBrush = BoxBorder, BorderThickness = new Thickness(0.6),
            Padding = new Thickness(pad), Child = grid,
        };
        var label = Label(name, side, 13.5);
        label.Margin = new Thickness(0, 8, 0, 0);
        var stack = new StackPanel { Margin = new Thickness(0, 0, gap, gap * 0.8) };
        stack.Children.Add(card); stack.Children.Add(label);
        return stack;
    }

    void ShowSearch()
    {
        string q = _search.Text.Trim();
        bool listing = _typing || q.Length > 0;
        _libBoxes.Visibility = listing ? Visibility.Collapsed : Visibility.Visible;
        _libList.Visibility = listing ? Visibility.Visible : Visibility.Collapsed;
        _libScroll.ScrollToTop();
        if (!listing) return;
        _libList.Children.Clear();
        var hits = q.Length == 0 ? _all : _all.Where(a => a.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase))
            .OrderByDescending(a => a.Name.StartsWith(q, StringComparison.CurrentCultureIgnoreCase)).ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        char letter = '\0';
        var card = new StackPanel();
        var wrap = new Border { CornerRadius = new CornerRadius(14), Background = Frozen(Color.FromArgb(0x60, 0x20, 0x20, 0x24)), Padding = new Thickness(14, 6, 14, 6), Child = card };
        foreach (var a in hits.Take(400))
        {
            char first = char.ToUpperInvariant(a.Name[0]);
            if (q.Length == 0 && first != letter)
            {
                letter = first;
                var h = Ui.Text(char.IsLetter(first) ? first.ToString() : "#", 13, FontWeights.SemiBold);
                h.Foreground = Frozen(Color.FromArgb(0xA0, 0xFF, 0xFF, 0xFF)); h.Margin = new Thickness(2, 10, 0, 4);
                card.Children.Add(h);
            }
            var app = a;
            var img = AppIcon(app, 40, card.Children.Count < 30);
            var name = Ui.Text(app.Name, 16); name.Foreground = White; name.VerticalAlignment = VerticalAlignment.Center; name.Margin = new Thickness(14, 0, 0, 0);
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            var row = new DockPanel { Margin = new Thickness(0, 5, 0, 5), Background = Brushes.Transparent, Cursor = Cursors.Hand };
            row.Children.Add(img); row.Children.Add(name);
            row.MouseLeftButtonUp += (_, e) => { if (_suppressTap) return; e.Handled = true; Launch(app, img); };
            row.MouseRightButtonUp += (_, e) => { e.Handled = true; IconMenu(app, row, home: false); };
            card.Children.Add(row);
        }
        if (hits.Count == 0) { var none = Ui.Text("No Results", 16); none.Foreground = White; none.HorizontalAlignment = HorizontalAlignment.Center; none.Margin = new Thickness(0, 20, 0, 20); card.Children.Add(none); }
        _libList.Children.Add(wrap);
    }

    /// <summary>The home screen never takes focus (it would pull the Dock and status bar around); only while you type in App Library search.</summary>
    void StartTyping()
    {
        if (_typing) return;
        _typing = true;
        var h = new WindowInteropHelper(this).Handle;
        Native.RemoveExStyle(h, Native.WS_EX_NOACTIVATE);
        WindowTracker.Activate(h);
        Activate();
        _search.Focus();
        ShowSearch();
    }

    void StopTyping()
    {
        if (!_typing) return;
        _typing = false;
        if (_search.Text.Length > 0) _search.Text = ""; else ShowSearch();
        Keyboard.ClearFocus();
        Native.AddExStyle(new WindowInteropHelper(this).Handle, Native.WS_EX_NOACTIVATE);
    }

    void ShowCategory(string name, List<CatalogApp> apps)
    {
        _overlay.Children.Clear();
        var dim = new Border { Background = Frozen(Color.FromArgb(0x70, 0, 0, 0)) };
        dim.MouseLeftButtonUp += (_, e) => { e.Handled = true; CloseOverlay(); };
        _overlay.Children.Add(dim);
        int cols = Height > Width ? 4 : 6;
        double cell = Math.Min(130, (Math.Min(Width * 0.8, 900) - 40) / cols);
        var grid = new WrapPanel { Width = cols * cell };
        foreach (var a in apps)
        {
            var app = a;
            var img = AppIcon(app, Math.Floor(cell * 0.56), true);
            var st = new StackPanel { Width = cell, Height = cell * 1.05, Background = Brushes.Transparent, Cursor = Cursors.Hand };
            st.Children.Add(img); st.Children.Add(Label(app.Name, cell - 10, 12));
            st.MouseLeftButtonUp += (_, e) => { e.Handled = true; CloseOverlay(); Launch(app, img); };
            st.MouseRightButtonUp += (_, e) => { e.Handled = true; IconMenu(app, st, home: false); };
            grid.Children.Add(st);
        }
        var title = Ui.Text(name, 28, FontWeights.Bold); title.Foreground = White; title.Margin = new Thickness(6, 0, 0, 18);
        var body = new StackPanel(); body.Children.Add(title); body.Children.Add(grid);
        var scroll = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, PanningMode = PanningMode.VerticalOnly, MaxHeight = Height * 0.72 };
        var panel = new Border
        {
            Child = scroll, CornerRadius = new CornerRadius(32), Padding = new Thickness(26, 24, 26, 20), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Background = Frozen(Color.FromArgb(0xCC, 0x2C, 0x2C, 0x30)), BorderBrush = BoxBorder, BorderThickness = new Thickness(0.6),
        };
        panel.MouseLeftButtonUp += (_, e) => e.Handled = true;
        _overlay.Children.Add(panel);
        _overlay.Visibility = Visibility.Visible;
        var s = new ScaleTransform(0.9, 0.9); panel.RenderTransform = s; panel.RenderTransformOrigin = new Point(0.5, 0.5);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        s.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
        s.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
        _overlay.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150)));
    }

    void CloseOverlay() { _overlay.Visibility = Visibility.Collapsed; _overlay.Children.Clear(); }

    /// <summary>Dock's App Library icon / Win key: jump to App Library.</summary>
    public void ShowLibrary()
    {
        SetEditing(false);
        CloseOverlay();
        GoTo(LibraryPage, true);
    }

    /// <summary>Back home: first page, nothing open on top.</summary>
    public void Reset()
    {
        CloseOverlay(); StopTyping();
        if (_page != 0) GoTo(0, true);
    }

    // ------------------------------------------------------------------ editing
    void IconMenu(CatalogApp app, FrameworkElement target, bool home)
    {
        bool onHome = _homeApps.Contains(app);
        var pins = Settings.Current.Pinned ??= new List<DockItem>();
        bool Pinned(DockItem p) => p.Launch.Equals(app.Launch, StringComparison.OrdinalIgnoreCase)
            || (app.ExePath != null && app.ExePath.Equals(p.ExePath, StringComparison.OrdinalIgnoreCase))
            || (app.IsStore && app.Id.Equals(p.Aumid, StringComparison.OrdinalIgnoreCase));
        bool inDock = pins.Any(Pinned);
        var items = new List<object>();
        if (home) items.Add(Ui.Item("Edit Home Screen", () => SetEditing(true)));
        items.Add(onHome ? Ui.Item("Remove from Home Screen", () => RemoveFromHome(app)) : Ui.Item("Add to Home Screen", () => AddToHome(app)));
        items.Add(Ui.Item(inDock ? "Remove from Dock" : "Keep in Dock", () =>
        {
            if (inDock) pins.RemoveAll(Pinned);
            else pins.Add(new DockItem { Name = app.Name, Launch = app.Launch, ExePath = app.ExePath, Aumid = app.IsStore ? app.Id : null });
            Settings.Commit();
            Shell.Current?.ReloadDock();
        }));
        items.Add(Ui.Sep());
        items.Add(Ui.Item("Delete App…", () => AppCatalog.Open("ms-settings:appsfeatures")));
        Ui.ShowMenu(Ui.Menu(items), target, PlacementMode.MousePoint, 0, 0);
    }

    void AddToHome(CatalogApp app)
    {
        var ids = Settings.Current.HomeApps ??= new List<string>();
        if (ids.Contains(app.Id, StringComparer.OrdinalIgnoreCase)) return;
        ids.Add(app.Id);
        Settings.Commit();
        _homeApps.Add(app);
        Build();
    }

    void RemoveFromHome(CatalogApp app)
    {
        var ids = Settings.Current.HomeApps ??= new List<string>();
        ids.RemoveAll(i => i.Equals(app.Id, StringComparison.OrdinalIgnoreCase));
        Settings.Commit();
        _homeApps.Remove(app);
        var t = _tiles.FirstOrDefault(x => x.App == app);
        if (t == null) { Build(); return; }
        // shrink away, then the rest close the gap
        var s = new ScaleTransform(1, 1); t.Root.RenderTransform = s; t.Root.RenderTransformOrigin = new Point(0.5, 0.4);
        var a = new DoubleAnimation(0, TimeSpan.FromMilliseconds(160));
        a.Completed += (_, _) => Build();
        s.BeginAnimation(ScaleTransform.ScaleXProperty, a);
        s.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(160)));
    }

    void SetEditing(bool on)
    {
        if (_editing == on) return;
        _editing = on;
        _done.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        foreach (var t in _tiles) { if (on) StartWiggle(t); else StopWiggle(t); }
    }

    static readonly Random Rng = new();

    static void StartWiggle(Tile t)
    {
        if (t.Minus != null) t.Minus.Visibility = Visibility.Visible;
        var a = new DoubleAnimation(-2.2, 2.2, TimeSpan.FromMilliseconds(130 + Rng.Next(30)))
        {
            AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, BeginTime = TimeSpan.FromMilliseconds(Rng.Next(120)),
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        };
        Timeline.SetDesiredFrameRate(a, 30);
        t.Wiggle.BeginAnimation(RotateTransform.AngleProperty, a);
    }

    static void StopWiggle(Tile t)
    {
        if (t.Minus != null) t.Minus.Visibility = Visibility.Collapsed;
        t.Wiggle.BeginAnimation(RotateTransform.AngleProperty, null);
        t.Wiggle.Angle = 0;
    }

    // ------------------------------------------------------------------ paging
    void BuildDots()
    {
        _dots.Children.Clear();
        for (int i = 0; i < _homePages + 1; i++)
        {
            int p = i;
            FrameworkElement dot = i < _homePages
                ? new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(4), Background = White }
                : new Border { Width = 9, Height = 9, CornerRadius = new CornerRadius(2), Background = White, RenderTransform = new RotateTransform(0) }; // App Library
            var hit = new Border { Child = dot, Background = Brushes.Transparent, Padding = new Thickness(5), Cursor = Cursors.Hand };
            hit.MouseLeftButtonUp += (_, e) => { e.Handled = true; GoTo(p, true); };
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
        _page = Math.Clamp(page, 0, LibraryPage);
        if (_page != LibraryPage) StopTyping();
        double to = -_page * Width;
        if (animate)
        {
            var a = new DoubleAnimation(to, TimeSpan.FromMilliseconds(300)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
            Timeline.SetDesiredFrameRate(a, 60);
            _stripX.BeginAnimation(TranslateTransform.XProperty, a);
        }
        else { _stripX.BeginAnimation(TranslateTransform.XProperty, null); _stripX.X = to; }
        UpdateDots();
    }

    // ------------------------------------------------------------------ touch
    Point _down;
    bool _pressed, _moved, _suppressTap, _longFired;
    string _mode = "";            // "" | page | scroll | search | drag
    double _scrollAtDown;
    Tile? _pressTile;
    readonly DispatcherTimer _long;
    readonly TranslateTransform _dragT = new();

    static Tile? TileFrom(object src)
    {
        for (var d = src as DependencyObject; d != null; d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is FrameworkElement f && f.Tag is Tile t) return t;
        return null;
    }

    void OnDown(object sender, MouseButtonEventArgs e)
    {
        _down = e.GetPosition(this);
        _pressed = true; _moved = false; _suppressTap = false; _longFired = false; _mode = "";
        _pressTile = _overlay.Visibility == Visibility.Visible ? null : TileFrom(e.OriginalSource);
        _scrollAtDown = _libScroll?.VerticalOffset ?? 0;
        if (_overlay.Visibility != Visibility.Visible && OnHomePage) { _long.Stop(); _long.Start(); }
    }

    void LongPress()
    {
        _long.Stop();
        if (!_pressed || _moved) return;
        _longFired = true; _suppressTap = true;
        if (_editing) return; // already jiggling: the press becomes a drag when the finger moves
        if (_pressTile != null) IconMenu(_pressTile.App, _pressTile.Root, home: true);
        else SetEditing(true);
    }

    void OnMove(object sender, MouseEventArgs e)
    {
        if (!_pressed || e.LeftButton != MouseButtonState.Pressed) { _pressed = false; _long.Stop(); return; }
        var p = e.GetPosition(this);
        double dx = p.X - _down.X, dy = p.Y - _down.Y;
        if (!_moved && Math.Abs(dx) + Math.Abs(dy) > 10) { _moved = true; _long.Stop(); }
        if (!_moved) return;
        if (_overlay.Visibility == Visibility.Visible) return; // the category sheet scrolls itself
        if (_mode == "")
        {
            if (_editing && _pressTile != null) { _mode = "drag"; BeginDrag(); }
            else if (Math.Abs(dx) > Math.Abs(dy)) _mode = "page";
            else if (_page == LibraryPage) _mode = "scroll";
            else if (dy > 0) _mode = "search";
            else _mode = "none";
            if (_mode != "none") CaptureMouse();
            _suppressTap = true;
        }
        switch (_mode)
        {
            case "page":
                _stripX.BeginAnimation(TranslateTransform.XProperty, null);
                _stripX.X = -_page * Width + dx * ((_page == 0 && dx > 0) || (_page == LibraryPage && dx < 0) ? 0.3 : 1);
                break;
            case "scroll": _libScroll.ScrollToVerticalOffset(_scrollAtDown - dy); break;
            case "drag": _dragT.X = dx; _dragT.Y = dy; break;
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
        if (IsMouseCaptured) ReleaseMouseCapture();
        switch (mode)
        {
            case "page":
                GoTo(dx < -Width * 0.12 ? _page + 1 : dx > Width * 0.12 ? _page - 1 : _page, true);
                e.Handled = true; return;
            case "search":
                if (dy > 70) Shell.Current?.ToggleSpotlight(); // swipe down on the Home Screen = Search, like iPad
                e.Handled = true; return;
            case "drag": EndDrag(p); e.Handled = true; return;
        }
        if (_longFired || _moved) { e.Handled = mode != ""; return; }
        // a tap on empty space: leave jiggle mode / close the keyboard
        if (_pressTile == null && IsBackground(e.OriginalSource))
        {
            if (_editing) SetEditing(false);
            if (_typing && _search.Text.Length == 0) StopTyping();
        }
    }

    bool IsBackground(object src) => src == _viewport || (src is Canvas c && _strip.Children.Contains(c)) || src is Image { Parent: Grid g } && g == _root || (src is Grid gg && _strip.Children.Contains(gg));

    void BeginDrag()
    {
        if (_pressTile == null) return;
        var root = _pressTile.Root;
        _dragT.X = _dragT.Y = 0;
        root.RenderTransform = new TransformGroup { Children = { new ScaleTransform(1.12, 1.12, _cellW / 2, _cellH / 2), _dragT } };
        Panel.SetZIndex(root, 10);
        root.Opacity = 0.9;
    }

    void EndDrag(Point p)
    {
        var t = _pressTile;
        if (t == null) return;
        t.Root.RenderTransform = null; t.Root.Opacity = 1; Panel.SetZIndex(t.Root, 0);
        // which slot is under the finger, on this page
        var inPage = new Point(p.X, p.Y - TopBar);
        var slots = Slots(Math.Max(_homeApps.Count, (_page + 1) * _cols * _rows));
        int target = -1;
        for (int i = 0; i < slots.Count; i++)
        {
            var (pg, c, r) = slots[i];
            if (pg != _page) continue;
            var pos = CellPos(c, r);
            if (new Rect(pos, new Size(_cellW, _cellH)).Contains(inPage)) { target = i; break; }
        }
        if (target < 0 || target == t.Index) { Build(); return; }
        target = Math.Min(target, _homeApps.Count - 1);
        _homeApps.RemoveAt(t.Index);
        _homeApps.Insert(target, t.App);
        Settings.Current.HomeApps = _homeApps.Select(a => a.Id).ToList();
        Settings.Commit();
        Build();
    }

    void OnWheel(object sender, MouseWheelEventArgs e)
    {
        if (_overlay.Visibility == Visibility.Visible) return;
        if (_page == LibraryPage && _libScroll.ExtentHeight > _libScroll.ViewportHeight && !(e.Delta > 0 && _libScroll.VerticalOffset <= 0))
        { _libScroll.ScrollToVerticalOffset(_libScroll.VerticalOffset - e.Delta); e.Handled = true; return; }
        if ((DateTime.Now - _lastWheel).TotalMilliseconds < 350) return;
        _lastWheel = DateTime.Now;
        GoTo(_page + (e.Delta < 0 ? 1 : -1), true);
        e.Handled = true;
    }
    DateTime _lastWheel;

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

    public void CloseHome() { _closing = true; Close(); }
}
