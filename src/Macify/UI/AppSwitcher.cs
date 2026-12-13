using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Macify.Core;

namespace Macify.UI;

/// <summary>
/// macOS-style ⌘Tab switcher: one icon per app (not per window), most recently used first, name under the selection.
/// Hold Alt, tap Tab to move, release Alt to switch. A quick tap switches straight to the previous app without drawing
/// anything. The window is small and only exists while Alt is held.
/// </summary>
public sealed class AppSwitcher
{
    sealed class Entry
    {
        public string Key = "", Name = "";
        public List<AppWindow> Windows = new();
        public Border Cell = null!;
    }

    const double Icon = 88, Pad = 14, CellGap = 4;

    Window? _win;
    StackPanel? _row;
    TextBlock? _label;
    Canvas? _canvas;
    Border? _panel;
    readonly List<Entry> _apps = new();
    int _sel;
    bool _active;
    readonly DispatcherTimer _showDelay;

    public AppSwitcher()
    {
        _showDelay = new DispatcherTimer(TimeSpan.FromMilliseconds(130), DispatcherPriority.Normal, (_, _) => { _showDelay!.Stop(); ShowWindow(); }, Dispatcher.CurrentDispatcher);
    }

    public bool Active => _active;

    // ------------------------------------------------------------------ commands from the keyboard hook
    public void Next() => Step(+1);
    public void Prev() => Step(-1);

    void Step(int dir)
    {
        if (!_active)
        {
            Begin();
            if (_apps.Count == 0) { _active = false; return; }
            // first press selects the previous app (index 1), Shift+first press the last one
            _sel = dir > 0 ? Math.Min(1, _apps.Count - 1) : _apps.Count - 1;
            _showDelay.Start();
            return;
        }
        if (_apps.Count == 0) return;
        _sel = (_sel + dir + _apps.Count) % _apps.Count;
        if (_win?.IsVisible == true) Highlight(); else { _showDelay.Stop(); ShowWindow(); }
    }

    public void Commit()
    {
        if (!_active) return;
        var target = _sel >= 0 && _sel < _apps.Count ? _apps[_sel] : null;
        End();
        if (target != null) Bring(target);
    }

    public void Cancel() { if (_active) End(); }

    /// <summary>⌘Q while switching: quit the selected app and keep the switcher open.</summary>
    public void QuitSelected()
    {
        if (!_active || _sel < 0 || _sel >= _apps.Count) return;
        foreach (var w in _apps[_sel].Windows) WindowTracker.Close(w.Hwnd);
        RemoveSelected();
    }

    /// <summary>⌘H while switching: hide (minimise) the selected app.</summary>
    public void HideSelected()
    {
        if (!_active || _sel < 0 || _sel >= _apps.Count) return;
        foreach (var w in _apps[_sel].Windows) WindowTracker.Minimize(w.Hwnd);
    }

    void RemoveSelected()
    {
        _apps.RemoveAt(_sel);
        if (_apps.Count == 0) { End(); return; }
        _sel = Math.Min(_sel, _apps.Count - 1);
        if (_win?.IsVisible == true) BuildRow();
    }

    // ------------------------------------------------------------------ model
    void Begin()
    {
        _active = true;
        _apps.Clear();
        // EnumWindows is top-to-bottom z-order, which is most-recently-used order; group windows by app
        var byKey = new Dictionary<string, Entry>();
        foreach (var w in WindowTracker.GetAppWindows())
        {
            if (!byKey.TryGetValue(w.GroupKey, out var e))
            {
                e = new Entry { Key = w.GroupKey, Name = WindowTracker.AppName(w) };
                byKey[w.GroupKey] = e;
                _apps.Add(e);
            }
            e.Windows.Add(w);
        }
        // apps whose every window is minimised go after the visible ones, like macOS
        var visible = _apps.Where(a => a.Windows.Any(w => !w.Minimized)).ToList();
        var hidden = _apps.Where(a => a.Windows.All(w => w.Minimized)).ToList();
        _apps.Clear(); _apps.AddRange(visible); _apps.AddRange(hidden);
        // if the foreground isn't one of these apps (desktop, Macify), start from the first app
        var fg = WindowTracker.Describe(WindowTracker.LastExternalForeground);
        if (fg != null && _apps.Count > 0 && _apps[0].Key != fg.GroupKey)
        {
            var cur = _apps.FirstOrDefault(a => a.Key == fg.GroupKey);
            if (cur != null) { _apps.Remove(cur); _apps.Insert(0, cur); }
        }
    }

    void End()
    {
        _active = false;
        _showDelay.Stop();
        if (_win != null) { _win.Hide(); _row?.Children.Clear(); }
        foreach (var a in _apps) a.Cell = null!;
    }

    static void Bring(Entry app)
    {
        var live = app.Windows.Where(w => Native.IsWindow(w.Hwnd)).ToList();
        if (live.Count == 0) return;
        if (live.All(w => Native.IsIconic(w.Hwnd)))
            foreach (var w in live.AsEnumerable().Reverse().Skip(1)) Native.ShowWindowAsync(w.Hwnd, Native.SW_RESTORE);
        var top = live.FirstOrDefault(w => !Native.IsIconic(w.Hwnd)) ?? live[0];
        WindowTracker.Activate(top.Hwnd);
    }

    // ------------------------------------------------------------------ view
    void EnsureWindow()
    {
        if (_win != null) return;
        _win = new Window { AllowsTransparency = true, Background = Brushes.Transparent, Title = "Macify App Switcher", SizeToContent = SizeToContent.WidthAndHeight };
        WinChrome.MakeShellWindow(_win, noActivate: true);
        _row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(Pad, Pad, Pad, Pad + 22) };
        _label = Ui.Text("", 13);
        _label.Foreground = Brushes.White;
        _label.IsHitTestVisible = false;
        _canvas = new Canvas { IsHitTestVisible = false };
        _canvas.Children.Add(_label);
        var grid = new Grid();
        grid.Children.Add(_row);
        grid.Children.Add(_canvas);
        _panel = new Border
        {
            Child = grid, CornerRadius = new CornerRadius(22), BorderThickness = new Thickness(0.6),
            Background = new SolidColorBrush(Color.FromArgb(0xD9, 0x26, 0x26, 0x28)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x50, 0xFF, 0xFF, 0xFF)),
        };
        _win.Content = _panel;
        _panel.SetResourceReference(System.Windows.Documents.TextElement.FontFamilyProperty, "MacFont");
    }

    void ShowWindow()
    {
        if (!_active || _apps.Count == 0) return;
        EnsureWindow();
        BuildRow();
        var (b, _, scale) = Native.PrimaryMonitor();
        _win!.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = _panel!.DesiredSize;
        _win.Left = b.Left / scale + (b.Width / scale - size.Width) / 2;
        _win.Top = b.Top / scale + (b.Height / scale - size.Height) / 2;
        _win.BeginAnimation(UIElement.OpacityProperty, null);
        _win.Opacity = 0;
        _win.Show();
        WinChrome.ToTop(_win);
        var fade = new DoubleAnimation(1, TimeSpan.FromMilliseconds(90));
        Timeline.SetDesiredFrameRate(fade, 60);
        _win.BeginAnimation(UIElement.OpacityProperty, fade);
        _win.Dispatcher.BeginInvoke(Highlight, DispatcherPriority.Loaded);
    }

    void BuildRow()
    {
        if (_row == null) return;
        _row.Children.Clear();
        // shrink icons so the row always fits on screen
        var (b, _, scale) = Native.PrimaryMonitor();
        double maxW = b.Width / scale - 80 - Pad * 2;
        double icon = Math.Max(40, Math.Min(Icon, maxW / Math.Max(1, _apps.Count) - 16 - CellGap));
        for (int i = 0; i < _apps.Count; i++)
        {
            var a = _apps[i];
            int index = i;
            var w0 = a.Windows.FirstOrDefault();
            var img = new Image
            {
                Width = icon, Height = icon,
                Source = w0 == null ? null : IconLoader.ForApp(w0.ExePath, w0.Aumid, null, icon * scale > 64 ? 128 : 64),
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            if (a.Windows.All(w => w.Minimized)) img.Opacity = 0.55;
            var cell = new Border { Child = img, Padding = new Thickness(8), Margin = new Thickness(CellGap / 2, 0, CellGap / 2, 0), CornerRadius = new CornerRadius(14), Background = Brushes.Transparent };
            cell.MouseEnter += (_, _) => { _sel = index; Highlight(); };
            cell.MouseLeftButtonUp += (_, _) => { _sel = index; Commit(); };
            a.Cell = cell;
            _row.Children.Add(cell);
        }
    }

    static readonly Brush SelBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)));
    static Brush Freeze(Brush b) { b.Freeze(); return b; }

    void Highlight()
    {
        if (!_active || _label == null) return;
        for (int i = 0; i < _apps.Count; i++)
            if (_apps[i].Cell != null) _apps[i].Cell.Background = i == _sel ? SelBrush : Brushes.Transparent;
        if (_sel < 0 || _sel >= _apps.Count || _apps[_sel].Cell == null) return;
        var cell = _apps[_sel].Cell;
        _label.Text = _apps[_sel].Name;
        _label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        try
        {
            var p = cell.TransformToAncestor(_panel!).Transform(new Point(0, 0));
            double cx = p.X + cell.ActualWidth / 2;
            double max = Math.Max(0, _panel!.ActualWidth - _label.DesiredSize.Width - 8);
            Canvas.SetLeft(_label, Math.Clamp(cx - _label.DesiredSize.Width / 2, 8, max));
            Canvas.SetTop(_label, p.Y + cell.ActualHeight + 4);
        }
        catch { }
    }
}
