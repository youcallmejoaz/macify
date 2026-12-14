using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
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
/// The iPad app switcher: every open app (also those you left by going home) as a big card in one row.
///   swipe sideways = scroll · tap a card = open it · flick a card up = close the app · tap empty space = home
/// </summary>
public sealed class TabletSwitcher : Window
{
    public static TabletSwitcher? Current { get; private set; }

    sealed class Card
    {
        public AppWindow Win = null!;
        public FrameworkElement Root = null!;
        public TranslateTransform Lift = new();
        public double X, W;
    }

    readonly Shell _shell;
    readonly Canvas _row = new();
    readonly TranslateTransform _scrollT = new();
    readonly List<Card> _cards = new();
    double _scroll, _maxScroll, _cardH, _top;
    // gesture state
    Point _down;
    Card? _pressCard;
    bool _pressed, _horizontal, _vertical;
    double _scrollAtDown;
    bool _closing;
    DateTime _openedAt;

    static ImageSource? _wallCache;
    static string? _wallCacheKey;

    static ImageSource? BlurredWallpaper()
    {
        try
        {
            string? wp = Personalize.CurrentWallpaper();
            if (string.IsNullOrEmpty(wp) || !File.Exists(wp)) return null;
            string key = wp + "|" + File.GetLastWriteTimeUtc(wp).Ticks;
            if (_wallCache != null && key == _wallCacheKey) return _wallCache;
            var bi = new BitmapImage();
            bi.BeginInit(); bi.UriSource = new Uri(wp); bi.DecodePixelWidth = 480; bi.CacheOption = BitmapCacheOption.OnLoad; bi.EndInit();
            bi.Freeze();
            int w = bi.PixelWidth, h = bi.PixelHeight;
            // a small, strongly blurred copy: scaled up it stays smooth, and it is drawn as a plain picture
            var img = new Image { Source = bi, Width = w, Height = h, Stretch = Stretch.Fill, Effect = new BlurEffect { Radius = 24, KernelType = KernelType.Gaussian } };
            var host = new Grid { Width = w, Height = h, ClipToBounds = true, Children = { img } };
            host.Measure(new Size(w, h)); host.Arrange(new Rect(0, 0, w, h));
            var rt = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            rt.Render(host);
            rt.Freeze();
            _wallCache = rt; _wallCacheKey = key;
            return rt;
        }
        catch { return null; }
    }

    /// <summary>Make the blurred wallpaper ahead of time, so the first swipe opens the switcher at once.</summary>
    public static void Prewarm() => BlurredWallpaper();

    public static void Toggle(Shell shell)
    {
        if (Current != null) { Current.Dismiss(null, home: false); return; }
        Current = new TabletSwitcher(shell);
        Current.Open();
    }

    TabletSwitcher(Shell shell)
    {
        _shell = shell;
        Title = "App Switcher";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        Background = new LinearGradientBrush(Color.FromRgb(0x3A, 0x4A, 0x6B), Color.FromRgb(0x1C, 0x1F, 0x2B), 90);

        var grid = new Grid();
        // the blurred wallpaper is made once and reused: a live full-screen blur costs every frame
        var wall = new Image { Stretch = Stretch.UniformToFill, Source = BlurredWallpaper() };
        grid.Children.Add(wall);
        grid.Children.Add(new Border { Background = new SolidColorBrush(Color.FromArgb(0x66, 0, 0, 0)) });
        _row.RenderTransform = _scrollT;
        grid.Children.Add(_row);
        Content = grid;
        grid.SetResourceReference(TextElement.FontFamilyProperty, "MacFont");

        SourceInitialized += (_, _) => Native.AddExStyle(new WindowInteropHelper(this).Handle, Native.WS_EX_TOOLWINDOW);
        Deactivated += (_, _) =>
        {
            if (_closing) return;
            // right after opening, the app that was in front can grab focus back as the swipe ends: take it back
            if ((DateTime.Now - _openedAt).TotalMilliseconds < 1500)
            {
                Dispatcher.BeginInvoke(() => { if (!_closing) { WindowTracker.Activate(new WindowInteropHelper(this).Handle); Activate(); } }, DispatcherPriority.Input);
                return;
            }
            Log.Info("switcher deactivated by " + Native.GetClass(Native.GetForegroundWindow()));
            Dismiss(null, home: false);
        }; // something else came forward: just get out of the way
        KeyDown += (_, e) => { if (e.Key == Key.Escape) { if (Settings.Current.DebugPager) Log.Info($"switcher: Esc at {DateTime.Now:HH:mm:ss.fff}"); Dismiss(null, home: false); } };
        PreviewMouseLeftButtonDown += OnDown;
        PreviewMouseMove += OnMove;
        PreviewMouseLeftButtonUp += OnUp;
        Closed += (_, _) => { if (Current == this) Current = null; };
    }

    void Open()
    {
        var (b, _, scale) = Native.PrimaryMonitor();
        Left = b.Left / scale; Top = b.Top / scale; Width = b.Width / scale; Height = b.Height / scale;

        // front-most first = most recently used first, like iPad
        var wins = WindowTracker.GetAppWindows();
        foreach (var w in wins) AppSnapshots.Capture(w.Hwnd); // fresh pictures of what's on screen; minimised ones keep their last
        bool portrait = Height > Width;
        _cardH = Math.Round(Height * (portrait ? 0.40 : 0.56));
        _top = (Height - _cardH) / 2 + 18;
        double gap = Math.Round(Width * 0.045), x = 0;
        foreach (var w in wins)
        {
            var c = MakeCard(w, out double cw);
            c.X = x; c.W = cw;
            Canvas.SetLeft(c.Root, x); Canvas.SetTop(c.Root, _top - 44);
            _row.Children.Add(c.Root);
            _cards.Add(c);
            x += cw + gap;
        }
        double total = Math.Max(0, x - gap);
        // short rows sit centred; long rows start at the left margin and scroll
        double margin = Math.Max(40, (Width - total) / 2);
        foreach (var c in _cards) { c.X += margin; Canvas.SetLeft(c.Root, c.X); }
        _maxScroll = Math.Max(0, total + margin * 2 - Width);

        if (_cards.Count == 0)
        {
            var t = Ui.Text("No Recent Apps", 20, FontWeights.SemiBold, "Fg");
            t.Foreground = Brushes.White;
            t.HorizontalAlignment = HorizontalAlignment.Center; t.VerticalAlignment = VerticalAlignment.Center;
            ((Grid)Content).Children.Add(t);
        }

        Opacity = 0;
        _openedAt = DateTime.Now;
        _row.RenderTransformOrigin = new Point(0.5, 0.5);
        Show();
        WindowTracker.Activate(new WindowInteropHelper(this).Handle);
        Activate();
        var fade = new DoubleAnimation(1, TimeSpan.FromMilliseconds(160));
        BeginAnimation(OpacityProperty, fade);
        var grow = new ScaleTransform(0.94, 0.94, Width / 2, Height / 2);
        ((Grid)Content).Children[2].RenderTransform = new TransformGroup { Children = { grow, _scrollT } };
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        grow.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease });
        grow.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease });
    }

    Card MakeCard(AppWindow w, out double cardW)
    {
        var snap = AppSnapshots.Get(w.Hwnd);
        double aspect = snap != null ? snap.PixelWidth / (double)Math.Max(1, snap.PixelHeight)
                      : Native.GetWindowRect(w.Hwnd, out var r) && r.Height > 0 && !w.Minimized ? r.Width / (double)r.Height : Width / Height;
        aspect = Math.Clamp(aspect, 0.5, 2.0);
        cardW = Math.Round(_cardH * aspect);

        var card = new Card { Win = w };
        var face = new Border
        {
            Width = cardW, Height = _cardH, CornerRadius = new CornerRadius(18), ClipToBounds = true,
            Background = new SolidColorBrush(Color.FromRgb(0xF2, 0xF2, 0xF5)),
            Effect = new DropShadowEffect { BlurRadius = 30, ShadowDepth = 6, Opacity = 0.35 },
        };
        var icon = IconLoader.ForApp(w.ExePath, w.Aumid, null, 128);
        if (icon != null && Settings.Current.MacIcons) icon = IconStyler.Style(icon, 128) ?? icon;
        if (snap != null)
            face.Child = new Image { Source = snap, Stretch = Stretch.UniformToFill, VerticalAlignment = VerticalAlignment.Top };
        else
            face.Child = new Image { Source = icon, Width = 96, Height = 96 }; // no picture yet: the app's icon
        // rounded clip for the picture
        double fw = cardW;
        face.Loaded += (_, _) => face.Clip = new RectangleGeometry(new Rect(0, 0, fw, _cardH), 18, 18);

        var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4, 0, 0, 10), Height = 34 };
        if (icon != null) head.Children.Add(new Image { Source = icon, Width = 30, Height = 30, Margin = new Thickness(0, 0, 8, 0) });
        var name = Ui.Text(WindowTracker.AppName(w), 15, FontWeights.SemiBold, "Fg");
        name.Foreground = Brushes.White;
        name.MaxWidth = Math.Max(80, cardW - 40);
        head.Children.Add(name);

        var stack = new StackPanel { RenderTransform = card.Lift };
        stack.Children.Add(head);
        stack.Children.Add(face);
        card.Root = stack;
        face.CacheMode = new BitmapCache(); // the shadow and picture are drawn once, then just moved
        return card;
    }

    // ------------------------------------------------------------------ touch / mouse
    void OnDown(object? s, MouseButtonEventArgs e)
    {
        if (_closing) return;
        _down = e.GetPosition(this);
        _pressed = true; _horizontal = _vertical = false;
        _scrollAtDown = _scroll;
        _pressCard = CardAt(_down);
        CaptureMouse();
        e.Handled = true;
    }

    void OnMove(object? s, MouseEventArgs e)
    {
        if (!_pressed) return;
        var p = e.GetPosition(this);
        double dx = p.X - _down.X, dy = p.Y - _down.Y;
        if (!_horizontal && !_vertical && Math.Max(Math.Abs(dx), Math.Abs(dy)) > 10)
        {
            if (Math.Abs(dx) > Math.Abs(dy)) _horizontal = true;
            else if (_pressCard != null && dy < 0) _vertical = true;
        }
        if (_horizontal)
        {
            double target = _scrollAtDown - dx;
            // rubber band past the ends
            if (target < 0) target *= 0.35; else if (target > _maxScroll) target = _maxScroll + (target - _maxScroll) * 0.35;
            SetScroll(target);
        }
        else if (_vertical && _pressCard != null)
        {
            _pressCard.Lift.Y = Math.Min(0, dy);
            _pressCard.Root.Opacity = Math.Clamp(1 + dy / (_cardH * 1.2), 0.3, 1);
        }
    }

    void OnUp(object? s, MouseButtonEventArgs e)
    {
        if (!_pressed) return;
        _pressed = false;
        ReleaseMouseCapture();
        var p = e.GetPosition(this);
        double dy = p.Y - _down.Y;
        if (_horizontal) { SnapScroll(); return; }
        if (_vertical && _pressCard != null)
        {
            if (dy < -_cardH * 0.25) CloseCard(_pressCard);
            else { _pressCard.Lift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(160))); _pressCard.Root.Opacity = 1; }
            return;
        }
        // a tap
        Dismiss(CardAt(p), home: true);
    }

    Card? CardAt(Point p)
    {
        foreach (var c in _cards)
        {
            double x = c.X - _scroll;
            if (p.X >= x && p.X <= x + c.W && p.Y >= _top - 44 && p.Y <= _top + _cardH) return c;
        }
        return null;
    }

    void SetScroll(double v) { _scroll = v; _scrollT.X = -v; }

    void SnapScroll()
    {
        double target = Math.Clamp(_scroll, 0, _maxScroll);
        if (Math.Abs(target - _scroll) < 0.5) return;
        var start = _scroll; var t0 = DateTime.Now;
        var timer = new DispatcherTimer(DispatcherPriority.Render, Dispatcher) { Interval = TimeSpan.FromMilliseconds(12) };
        timer.Tick += (_, _) =>
        {
            double k = Math.Min(1, (DateTime.Now - t0).TotalMilliseconds / 180);
            SetScroll(start + (target - start) * (1 - Math.Pow(1 - k, 3)));
            if (k >= 1) timer.Stop();
        };
        timer.Start();
    }

    /// <summary>The card flies up and the app is asked to close (it may still ask to save); the row closes the gap.</summary>
    void CloseCard(Card c)
    {
        var up = new DoubleAnimation(-(_top + _cardH + 60), TimeSpan.FromMilliseconds(180)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } };
        up.Completed += (_, _) =>
        {
            Native.PostMessage(c.Win.Hwnd, 0x0010 /*WM_CLOSE*/, IntPtr.Zero, IntPtr.Zero);
            AppSnapshots.Forget(c.Win.Hwnd);
            int i = _cards.IndexOf(c);
            _row.Children.Remove(c.Root);
            _cards.Remove(c);
            if (_cards.Count == 0) { Dismiss(null, home: true); return; }
            double shift = c.W + Math.Round(Width * 0.045);
            for (int k = i; k < _cards.Count; k++)
            {
                var other = _cards[k];
                other.X -= shift;
                var a = new DoubleAnimation(other.X, TimeSpan.FromMilliseconds(200)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
                other.Root.BeginAnimation(Canvas.LeftProperty, a);
            }
            _maxScroll = Math.Max(0, _maxScroll - shift);
            SnapScroll();
        };
        c.Lift.BeginAnimation(TranslateTransform.YProperty, up);
    }

    /// <summary>Close the switcher: open the chosen app, or (tap on empty space) go home.</summary>
    void Dismiss(Card? chosen, bool home)
    {
        if (_closing) return;
        _closing = true;
        if (Settings.Current.DebugPager) Log.Info($"switcher: dismiss (home={home}) at {DateTime.Now:HH:mm:ss.fff}");
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(140));
        fade.Completed += (_, _) =>
        {
            Close();
            if (chosen != null)
            {
                WindowTracker.Activate(chosen.Win.Hwnd);
                TabletMode.MaximizeIfApp(chosen.Win.Hwnd);
            }
            else if (home) _shell.GoHome();
        };
        BeginAnimation(OpacityProperty, fade);
    }

    public void CloseQuietly() => Dismiss(null, home: false);
}
