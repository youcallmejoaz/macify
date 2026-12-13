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
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Macify.Core;

namespace Macify.UI;

/// <summary>Mission Control: every open window as a live thumbnail (DWM), laid out over a blurred wallpaper.</summary>
public sealed class MissionControlWindow : Window
{
    sealed class Item
    {
        public AppWindow Win = null!;
        public IntPtr Thumb;
        public Native.RECT From, To;
        public Rect ToDip;
        public Border Highlight = null!;
        public TextBlock Label = null!;
    }

    readonly Canvas _canvas;
    readonly Image _wallpaper;
    readonly List<Item> _items = new();
    DispatcherTimer? _anim;
    DateTime _animStart;
    bool _closing;
    double _scale = 1;
    Item? _hover;

    /// <summary>iPad app switcher: flick a card up to close that app.</summary>
    public bool SwipeToClose { get; init; }
    Item? _pressItem;
    Point _pressAt;
    double _dragY;

    public MissionControlWindow()
    {
        Title = "Mission Control";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        // shown if no wallpaper image can be read (solid colour, Spotlight): a soft gradient, never a black void
        Background = new LinearGradientBrush(Color.FromRgb(0x3A, 0x4A, 0x6B), Color.FromRgb(0x1C, 0x1F, 0x2B), 90);
        var grid = new Grid();
        _wallpaper = new Image { Stretch = Stretch.UniformToFill, Effect = new BlurEffect { Radius = 40, KernelType = KernelType.Gaussian } };
        grid.Children.Add(_wallpaper);
        grid.Children.Add(new Border { Background = new SolidColorBrush(Color.FromArgb(0x55, 0, 0, 0)) });
        _canvas = new Canvas();
        grid.Children.Add(_canvas);
        Content = grid;
        grid.SetResourceReference(TextElement.FontFamilyProperty, "MacFont");

        SourceInitialized += (_, _) => Native.AddExStyle(new WindowInteropHelper(this).Handle, Native.WS_EX_TOOLWINDOW);
        KeyDown += (_, e) =>
        {
            if (e.Key is Key.Escape) Dismiss(null);
            else if (e.Key == Key.Enter && _hover != null) Dismiss(_hover);
        };
        MouseMove += (_, e) => UpdateHover(e.GetPosition(_canvas));
        MouseLeftButtonDown += (_, e) =>
        {
            if (!SwipeToClose || _closing) return;
            _pressAt = e.GetPosition(_canvas); _pressItem = HitTest(_pressAt); _dragY = 0;
            if (_pressItem != null) CaptureMouse();
        };
        MouseMove += (_, e) =>
        {
            if (_pressItem == null || e.LeftButton != MouseButtonState.Pressed) return;
            _dragY = Math.Min(0, e.GetPosition(_canvas).Y - _pressAt.Y);
            MoveCard(_pressItem, _dragY);
        };
        MouseLeftButtonUp += (_, e) =>
        {
            var p = e.GetPosition(_canvas);
            if (_pressItem != null)
            {
                var it = _pressItem; _pressItem = null; ReleaseMouseCapture();
                if (_dragY < -90) { CloseCard(it); return; }
                if (_dragY < -8) { MoveCard(it, 0); return; } // not far enough: spring back
            }
            Dismiss(HitTest(p));
        };
        Deactivated += (_, _) => { if (!_closing) { Log.Info("mission control deactivated by " + Native.GetClass(Native.GetForegroundWindow())); Dismiss(null); } };
    }

    public static void Open()
    {
        var w = new MissionControlWindow();
        w.ShowAll();
    }

    /// <summary>Show every window, or (App Exposé) only the windows of one app.</summary>
    internal void ShowAll(string? onlyApp = null)
    {
        var (b, _, scale) = Native.PrimaryMonitor();
        _scale = scale;
        Left = b.Left / scale; Top = b.Top / scale; Width = b.Width / scale; Height = b.Height / scale;
        try
        {
            string? wp = Personalize.CurrentWallpaper();
            if (string.IsNullOrEmpty(wp) || !File.Exists(wp))
                wp = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Microsoft\Windows\Themes\TranscodedWallpaper");
            if (!File.Exists(wp)) wp = Path.Combine(Settings.Dir, "wallpaper-backup");
            if (File.Exists(wp))
            {
                var bi = new BitmapImage();
                bi.BeginInit(); bi.UriSource = new Uri(wp); bi.DecodePixelWidth = 1280; bi.CacheOption = BitmapCacheOption.OnLoad; bi.EndInit();
                _wallpaper.Source = bi;
            }
        }
        catch { }

        var windows = WindowTracker.GetAppWindows().Where(w => !w.Minimized && (onlyApp == null || w.GroupKey == onlyApp)).ToList();
        Show();
        Activate();
        WindowTracker.Activate(new WindowInteropHelper(this).Handle);
        IntPtr me = new WindowInteropHelper(this).Handle;

        foreach (var w in windows)
        {
            if (Native.DwmRegisterThumbnail(me, w.Hwnd, out IntPtr thumb) != 0) continue;
            Native.GetWindowRect(w.Hwnd, out var r);
            r.Left -= b.Left; r.Right -= b.Left; r.Top -= b.Top; r.Bottom -= b.Top;
            _items.Add(new Item { Win = w, Thumb = thumb, From = r });
        }
        Layout(b);
        foreach (var it in _items) Apply(it, it.From, 255);
        _animStart = DateTime.Now;
        _anim = new DispatcherTimer(TimeSpan.FromMilliseconds(12), DispatcherPriority.Render, (_, _) => Step(), Dispatcher);
        _anim.Start();
        if (_items.Count == 0)
        {
            var t = Ui.Text("No open windows", 20, FontWeights.SemiBold);
            t.Foreground = Brushes.White;
            Canvas.SetLeft(t, Width / 2 - 80); Canvas.SetTop(t, Height / 2 - 14);
            _canvas.Children.Add(t);
        }
    }

    /// <summary>Grid layout that keeps each window's aspect ratio and fills the screen sensibly.</summary>
    void Layout(Native.RECT screen)
    {
        int n = _items.Count;
        if (n == 0) return;
        double sw = screen.Width, sh = screen.Height;
        double padTop = 70 * _scale, padSide = 60 * _scale, padBottom = 80 * _scale, gap = 40 * _scale, labelH = 28 * _scale;
        double areaW = sw - padSide * 2, areaH = sh - padTop - padBottom;
        int bestCols = 1; double bestScale = 0;
        for (int cols = 1; cols <= n; cols++)
        {
            int rows = (int)Math.Ceiling(n / (double)cols);
            double cellW = (areaW - gap * (cols - 1)) / cols, cellH = (areaH - gap * (rows - 1)) / rows - labelH;
            double s = _items.Min(i => Math.Min(cellW / Math.Max(i.From.Width, 1), cellH / Math.Max(i.From.Height, 1)));
            if (s > bestScale) { bestScale = s; bestCols = cols; }
        }
        int c = bestCols, rCount = (int)Math.Ceiling(n / (double)c);
        double cw = (areaW - gap * (c - 1)) / c, ch = (areaH - gap * (rCount - 1)) / rCount;
        for (int i = 0; i < n; i++)
        {
            var it = _items[i];
            int row = i / c, col = i % c;
            int inRow = Math.Min(c, n - row * c);
            double rowOffset = (c - inRow) * (cw + gap) / 2;          // centre short last row
            double s = Math.Min(1, Math.Min(cw / Math.Max(it.From.Width, 1), (ch - labelH) / Math.Max(it.From.Height, 1)));
            double w = it.From.Width * s, h = it.From.Height * s;
            double x = padSide + rowOffset + col * (cw + gap) + (cw - w) / 2;
            double y = padTop + row * (ch + gap) + (ch - labelH - h) / 2;
            it.To = new Native.RECT { Left = (int)x, Top = (int)y, Right = (int)(x + w), Bottom = (int)(y + h) };
            it.ToDip = new Rect(x / _scale, y / _scale, w / _scale, h / _scale);

            var hl = new Border { Width = it.ToDip.Width + 8, Height = it.ToDip.Height + 8, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(3), BorderBrush = new SolidColorBrush(Color.FromRgb(0x0A, 0x84, 0xFF)), Visibility = Visibility.Hidden };
            Canvas.SetLeft(hl, it.ToDip.X - 4); Canvas.SetTop(hl, it.ToDip.Y - 4);
            _canvas.Children.Add(hl);
            it.Highlight = hl;

            string name = WindowTracker.FriendlyName(it.Win.ExePath, "");
            var label = new TextBlock
            {
                Text = string.IsNullOrEmpty(name) ? it.Win.Title : name + " — " + it.Win.Title, Foreground = Brushes.White, FontSize = 13,
                TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = Math.Max(it.ToDip.Width, 160), TextAlignment = TextAlignment.Center,
                Effect = new DropShadowEffect { BlurRadius = 6, ShadowDepth = 0, Opacity = 0.8 }, Opacity = 0,
            };
            label.SetResourceReference(TextBlock.FontFamilyProperty, "MacFont");
            label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(label, it.ToDip.X + (it.ToDip.Width - Math.Min(label.DesiredSize.Width, label.MaxWidth)) / 2);
            Canvas.SetTop(label, it.ToDip.Bottom + 8);
            _canvas.Children.Add(label);
            it.Label = label;
        }
    }

    void Step()
    {
        double t = Math.Min(1, (DateTime.Now - _animStart).TotalMilliseconds / 220.0);
        double e = 1 - Math.Pow(1 - t, 3);
        foreach (var it in _items)
        {
            var (from, to) = _closing ? (it.To, it.From) : (it.From, it.To);
            Apply(it, Lerp(from, to, e), 255);
            it.Label.Opacity = _closing ? 1 - e : e;
        }
        if (t >= 1)
        {
            _anim!.Stop();
            if (_closing) Finish();
        }
    }

    static Native.RECT Lerp(Native.RECT a, Native.RECT b, double t) => new()
    {
        Left = (int)(a.Left + (b.Left - a.Left) * t), Top = (int)(a.Top + (b.Top - a.Top) * t),
        Right = (int)(a.Right + (b.Right - a.Right) * t), Bottom = (int)(a.Bottom + (b.Bottom - a.Bottom) * t),
    };

    static void Apply(Item it, Native.RECT dest, byte opacity)
    {
        var p = new Native.DWM_THUMBNAIL_PROPERTIES
        {
            dwFlags = Native.DWM_TNP_RECTDESTINATION | Native.DWM_TNP_VISIBLE | Native.DWM_TNP_OPACITY | Native.DWM_TNP_SOURCECLIENTAREAONLY,
            rcDestination = dest, opacity = opacity, fVisible = true, fSourceClientAreaOnly = false,
        };
        Native.DwmUpdateThumbnailProperties(it.Thumb, ref p);
    }

    Item? HitTest(Point p) => _items.FirstOrDefault(i => i.Thumb != IntPtr.Zero && i.ToDip.Contains(p));

    void MoveCard(Item it, double dyDip)
    {
        int dy = (int)(dyDip * _scale);
        var r = it.To; r.Top += dy; r.Bottom += dy;
        byte alpha = (byte)Math.Clamp(255 + dyDip * 1.2, 60, 255);
        Apply(it, r, alpha);
        Canvas.SetTop(it.Label, it.ToDip.Bottom + 8 + dyDip);
        it.Label.Opacity = alpha / 255.0;
        it.Highlight.Visibility = Visibility.Hidden;
    }

    /// <summary>The card flies off the top and the app's window is asked to close (it may still ask to save).</summary>
    void CloseCard(Item it)
    {
        var start = DateTime.Now; double from = _dragY;
        var t = new DispatcherTimer(DispatcherPriority.Render, Dispatcher) { Interval = TimeSpan.FromMilliseconds(12) };
        t.Tick += (_, _) =>
        {
            double k = Math.Min(1, (DateTime.Now - start).TotalMilliseconds / 160.0);
            MoveCard(it, from + (-it.ToDip.Bottom - 40 - from) * k);
            if (k < 1) return;
            t.Stop();
            Native.DwmUnregisterThumbnail(it.Thumb); it.Thumb = IntPtr.Zero;
            _canvas.Children.Remove(it.Label); _canvas.Children.Remove(it.Highlight);
            _items.Remove(it);
            Native.PostMessage(it.Win.Hwnd, 0x0010 /*WM_CLOSE*/, IntPtr.Zero, IntPtr.Zero);
            if (_items.Count == 0) Dismiss(null);
        };
        t.Start();
    }

    void UpdateHover(Point p)
    {
        if (_closing) return;
        var hit = HitTest(p);
        if (hit == _hover) return;
        if (_hover != null) _hover.Highlight.Visibility = Visibility.Hidden;
        _hover = hit;
        if (_hover != null) _hover.Highlight.Visibility = Visibility.Visible;
    }

    Item? _chosen;

    internal void CloseAnimated() => Dismiss(null);

    void Dismiss(Item? chosen)
    {
        if (_closing) return;
        _closing = true;
        _chosen = chosen;
        foreach (var i in _items) i.Highlight.Visibility = Visibility.Hidden;
        _animStart = DateTime.Now;
        if (_anim == null || _items.Count == 0) { Finish(); return; }
        _anim.Start();
    }

    void Finish()
    {
        foreach (var it in _items) Native.DwmUnregisterThumbnail(it.Thumb);
        _items.Clear();
        var chosen = _chosen;
        Close();
        if (chosen != null) WindowTracker.Activate(chosen.Win.Hwnd);
    }
}
