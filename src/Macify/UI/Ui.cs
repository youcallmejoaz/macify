using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;
using Macify.Core;

namespace Macify.UI;

/// <summary>Tiny factory helpers so the UI code stays readable.</summary>
public static class Ui
{
    public static TextBlock Text(string text, double size = 13, FontWeight? weight = null, string fg = "Fg")
    {
        var t = new TextBlock { Text = text, FontSize = size, FontWeight = weight ?? FontWeights.Normal, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        t.SetResourceReference(TextBlock.FontFamilyProperty, "MacFont");
        t.SetResourceReference(TextBlock.ForegroundProperty, fg);
        return t;
    }

    public static TextBlock Glyph(string glyph, double size = 14, string fg = "Fg")
    {
        var t = new TextBlock { Text = glyph, FontSize = size, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        t.FontFamily = Theme.Icons;
        t.SetResourceReference(TextBlock.ForegroundProperty, fg);
        return t;
    }

    public static Button Plain(object content, Action? click = null, Thickness? padding = null)
    {
        var b = new Button { Content = content, Padding = padding ?? new Thickness(8, 1, 8, 1) };
        b.SetResourceReference(FrameworkElement.StyleProperty, "PlainButton");
        if (click != null) b.Click += (_, _) => click();
        return b;
    }

    public static Button MacButton(string text, Action click)
    {
        var b = new Button { Content = text };
        b.SetResourceReference(FrameworkElement.StyleProperty, "MacButton");
        b.Click += (_, _) => click();
        return b;
    }

    public static CheckBox Switch(bool value, Action<bool> changed)
    {
        var c = new CheckBox { IsChecked = value, VerticalAlignment = VerticalAlignment.Center };
        c.SetResourceReference(FrameworkElement.StyleProperty, "MacSwitch");
        c.Checked += (_, _) => changed(true);
        c.Unchecked += (_, _) => changed(false);
        return c;
    }

    public static Slider Slider(string style, double min, double max, double value, Action<double> changed)
    {
        var s = new Slider { Minimum = min, Maximum = max, Value = value };
        s.SetResourceReference(FrameworkElement.StyleProperty, style);
        s.ValueChanged += (_, e) => changed(e.NewValue);
        return s;
    }

    public static Border Card(UIElement child, string bg = "TileBg", double radius = 12, Thickness? padding = null)
    {
        var b = new Border { Child = child, CornerRadius = new CornerRadius(radius), Padding = padding ?? new Thickness(12) };
        b.SetResourceReference(Border.BackgroundProperty, bg);
        return b;
    }

    /// <summary>Round coloured icon used by Control Centre toggles.</summary>
    public static Border Circle(string glyph, bool on, double size = 30)
    {
        var b = new Border { Width = size, Height = size, CornerRadius = new CornerRadius(size / 2), Child = Glyph(glyph, size * 0.45, on ? "AccentFg" : "Fg") };
        b.SetResourceReference(Border.BackgroundProperty, on ? "Accent" : "HoverBg");
        return b;
    }

    public static ContextMenu Menu(IEnumerable<object> items)
    {
        var m = new ContextMenu();
        foreach (var i in items) m.Items.Add(i);
        return m;
    }

    public static MenuItem Item(string header, Action? click, bool enabled = true, bool isChecked = false, string gesture = "")
    {
        var mi = new MenuItem { Header = header, IsEnabled = enabled, IsChecked = isChecked, InputGestureText = gesture };
        if (click != null) mi.Click += (_, _) => click();
        return mi;
    }

    public static Separator Sep() => new();

    public static void ShowMenu(ContextMenu menu, FrameworkElement target, PlacementMode mode = PlacementMode.Bottom, double hOffset = -10, double vOffset = -6)
    {
        menu.PlacementTarget = target;
        menu.Placement = mode;
        menu.HorizontalOffset = hOffset;
        menu.VerticalOffset = vOffset;

        // The bar and the Dock never take focus, so on their own a menu gets no keys (Esc, arrows) and isn't told about
        // clicks elsewhere: it would stay stuck open. Like macOS, the menu's window takes focus while the menu is open,
        // then hands it back to the app that had it.
        var owner = Window.GetWindow(target);
        IntPtr h = owner == null ? IntPtr.Zero : new System.Windows.Interop.WindowInteropHelper(owner).Handle;
        if (h != IntPtr.Zero)
        {
            IntPtr before = Native.GetForegroundWindow();
            Native.RemoveExStyle(h, Native.WS_EX_NOACTIVATE);
            Macify.Core.WindowTracker.Activate(h);
            void Closed(object? sender, RoutedEventArgs e)
            {
                menu.Closed -= Closed;
                Native.AddExStyle(h, Native.WS_EX_NOACTIVATE);
                // after the chosen command has run: if nothing else took focus, give it back
                menu.Dispatcher.BeginInvoke(() =>
                {
                    if (Native.GetForegroundWindow() == h && before != IntPtr.Zero && before != h && Native.IsWindowVisible(before))
                        Macify.Core.WindowTracker.Activate(before);
                }, System.Windows.Threading.DispatcherPriority.Background);
            }
            menu.Closed += Closed;
        }
        menu.IsOpen = true;
        menu.Focus();
        WatchForDismiss(menu, target);
    }

    /// <summary>Close the menu on Esc or a click anywhere outside it, whatever has focus. Windows only tells a menu about
    /// outside clicks when its window is in front, which a shell bar can't always be.</summary>
    static void WatchForDismiss(ContextMenu menu, FrameworkElement target)
    {
        bool wasDown = true; // ignore the press that opened the menu
        var timer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Input, menu.Dispatcher) { Interval = TimeSpan.FromMilliseconds(30) };
        void Stop(object? s, RoutedEventArgs e) { timer.Stop(); menu.Closed -= Stop; }
        menu.Closed += Stop;
        timer.Tick += (_, _) =>
        {
            if (!menu.IsOpen) { timer.Stop(); return; }
            if ((Native.GetAsyncKeyState(0x1B) & 0x8000) != 0) { menu.IsOpen = false; return; } // Esc
            bool down = (Native.GetAsyncKeyState(0x01) & 0x8000) != 0 || (Native.GetAsyncKeyState(0x02) & 0x8000) != 0;
            if (down && !wasDown && Native.GetCursorPos(out var p) && !Inside(menu, p) && !Inside(target, p) && !InSubmenu(menu, p))
                menu.IsOpen = false;
            wasDown = down;
        };
        timer.Start();
    }

    static bool Inside(FrameworkElement e, Native.POINT p)
    {
        if (!e.IsVisible || PresentationSource.FromVisual(e) == null) return false;
        var tl = e.PointToScreen(new Point(0, 0));
        var br = e.PointToScreen(new Point(e.ActualWidth, e.ActualHeight));
        return p.X >= tl.X && p.X <= br.X && p.Y >= tl.Y && p.Y <= br.Y;
    }

    static bool InSubmenu(ItemsControl menu, Native.POINT p)
    {
        foreach (var item in menu.Items)
            if (item is MenuItem mi && mi.IsSubmenuOpen)
            {
                foreach (var sub in mi.Items)
                    if (mi.ItemContainerGenerator.ContainerFromItem(sub) is FrameworkElement fe && Inside(fe, p)) return true;
                if (InSubmenu(mi, p)) return true;
            }
        return false;
    }

    /// <summary>The Windows logo drawn as four squares (fallback when the SF Pro Apple glyph isn't available).</summary>
    public static UIElement WindowsLogo(double size, string fg = "Fg")
    {
        var g = new Grid { Width = size, Height = size };
        double s = size * 0.46;
        foreach (var (x, y) in new[] { (0.0, 0.0), (1.0, 0.0), (0.0, 1.0), (1.0, 1.0) })
        {
            var r = new Rectangle { Width = s, Height = s, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(x * (size - s), y * (size - s), 0, 0) };
            r.SetResourceReference(Shape.FillProperty, fg);
            g.Children.Add(r);
        }
        return g;
    }

    public static UIElement Logo(double size)
    {
        if (Theme.HasSFPro)
        {
            var t = Text("", size + 3);
            t.Margin = new Thickness(0, -2, 0, 0);
            return t;
        }
        return WindowsLogo(size - 2);
    }

    /// <summary>Draws a Mac-style battery icon.</summary>
    public static UIElement BatteryIcon(int percent, bool charging)
    {
        var g = new Grid { Width = 26, Height = 12, VerticalAlignment = VerticalAlignment.Center };
        var body = new Border { Width = 23, Height = 12, CornerRadius = new CornerRadius(3.5), BorderThickness = new Thickness(1), HorizontalAlignment = HorizontalAlignment.Left, Opacity = 0.9 };
        body.SetResourceReference(Border.BorderBrushProperty, "FgDim");
        var fill = new Border
        {
            Height = 8, CornerRadius = new CornerRadius(1.5), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(2, 0, 0, 0),
            Width = Math.Max(1.5, 19 * Math.Clamp(percent, 0, 100) / 100.0),
        };
        if (percent <= 20 && !charging) fill.Background = new SolidColorBrush(Color.FromRgb(0xFF, 0x45, 0x3A));
        else if (charging) fill.Background = new SolidColorBrush(Color.FromRgb(0x30, 0xD1, 0x58));
        else fill.SetResourceReference(Border.BackgroundProperty, "Fg");
        var nub = new Border { Width = 2, Height = 4, CornerRadius = new CornerRadius(0, 1, 1, 0), HorizontalAlignment = HorizontalAlignment.Right, Opacity = 0.6 };
        nub.SetResourceReference(Border.BackgroundProperty, "FgDim");
        g.Children.Add(body);
        g.Children.Add(fill);
        g.Children.Add(nub);
        if (charging)
        {
            var bolt = Glyph("", 9, "Fg"); // lightning bolt
            bolt.Margin = new Thickness(0, 0, 3, 0);
            g.Children.Add(bolt);
        }
        return g;
    }

    /// <summary>Control Centre icon: two little toggle pills.</summary>
    public static UIElement ControlCenterIcon()
    {
        var sp = new StackPanel { Width = 16, VerticalAlignment = VerticalAlignment.Center };
        for (int i = 0; i < 2; i++)
        {
            var pill = new Border { Height = 6, CornerRadius = new CornerRadius(3), BorderThickness = new Thickness(1.2), Margin = new Thickness(0, i == 0 ? 0 : 2, 0, 0) };
            pill.SetResourceReference(Border.BorderBrushProperty, "Fg");
            var dot = new Ellipse { Width = 4, Height = 4, HorizontalAlignment = i == 0 ? HorizontalAlignment.Right : HorizontalAlignment.Left, Margin = new Thickness(0.5, 0, 0.5, 0) };
            dot.SetResourceReference(Shape.FillProperty, "Fg");
            pill.Child = dot;
            sp.Children.Add(pill);
        }
        return sp;
    }
}
