using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Threading;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Macify.Core;

namespace Macify.UI;

/// <summary>
/// The iPad home indicator: a pill at the bottom of the screen while an app is open.
///   flick up → Home · swipe up and pause → app switcher (Mission Control) · short swipe up → show the Dock
///   swipe left / right → previous / next app
/// A tiny window: costs nothing until touched.
/// </summary>
public sealed class HomeIndicator
{
    const double W = 300, H = 44; // tall enough that a touch on the bar lands on Macify, not on Windows' edge zone
    readonly Window _win;
    readonly Rectangle _pill;
    readonly Shell _shell;
    Point _start;
    DateTime _startAt;
    bool _down;
    // finger tracking runs on its own thread so a busy UI thread can't blur "still moving" vs "resting"
    volatile bool _polling;
    long _lastMoveTick;                     // Environment.TickCount64 of the last real movement
    long _liftTick;                         // when the finger came up (0 = still down)
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int i);
    readonly DispatcherTimer _track;
    bool _darkPill;
    readonly DispatcherTimer _contrast;

    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("gdi32.dll")] static extern uint GetPixel(IntPtr dc, int x, int y);

    public HomeIndicator(Shell shell)
    {
        _shell = shell;
        _win = new Window { AllowsTransparency = true, Background = Brushes.Transparent, Title = "Macify Home Indicator", Width = W, Height = H };
        WinChrome.MakeShellWindow(_win, noActivate: true);
        var root = new Grid { Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)), Cursor = Cursors.Hand };
        _pill = new Rectangle
        {
            Width = 150, Height = 5, RadiusX = 2.5, RadiusY = 2.5, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 8),
        };
        SetPill(dark: true);
        // like iPadOS: the pill turns dark over light content and light over dark content
        _contrast = new DispatcherTimer(TimeSpan.FromMilliseconds(1000), DispatcherPriority.Background, (_, _) => UpdateContrast(), Dispatcher.CurrentDispatcher);
        root.Children.Add(_pill);
        _win.Content = root;

        // A window that isn't in front can't keep hold of the finger once it leaves the window, so while a finger is
        // down the (invisible) indicator grows to cover the screen: the whole swipe stays ours.
        root.MouseLeftButtonDown += (_, e) =>
        {
            _down = true; _startAt = DateTime.Now;
            // where the finger actually landed (from the event), not where it is by the time we get here
            var sp = root.PointToScreen(e.GetPosition(root));
            double sc = Native.PrimaryMonitor().Item3;
            _start = new Point(sp.X / sc, sp.Y / sc);
            StartPolling();
            var (b, _, scale) = Native.PrimaryMonitor();
            _win.Left = b.Left / scale; _win.Width = b.Width / scale; _win.Top = b.Top / scale; _win.Height = b.Height / scale;
            root.CaptureMouse(); e.Handled = true;
            _track.Start();
        };
        // follow the finger by polling: move messages aren't delivered reliably to a window that isn't in front
        _track = new DispatcherTimer(TimeSpan.FromMilliseconds(15), DispatcherPriority.Input, (_, _) => Track(), Dispatcher.CurrentDispatcher);
        root.MouseLeftButtonUp += (_, e) =>
        {
            if (!_down) return;
            e.Handled = true;
            End(true);
        };
        root.LostMouseCapture += (_, _) => { if (_down) End(false); };
    }

    static Point Cursor()
    {
        Native.GetCursorPos(out var p);
        double scale = Native.PrimaryMonitor().Item3;
        return new Point(p.X / scale, p.Y / scale);
    }

    void StartPolling()
    {
        Interlocked.Exchange(ref _lastMoveTick, Environment.TickCount64);
        Interlocked.Exchange(ref _liftTick, 0);
        int vk = GetSystemMetrics(23 /*SM_SWAPBUTTON*/) != 0 ? 2 : 1;
        _polling = true;
        new Thread(() =>
        {
            Native.GetCursorPos(out var last);
            while (_polling)
            {
                Thread.Sleep(8);
                Native.GetCursorPos(out var p);
                int ddx = p.X - last.X, ddy = p.Y - last.Y;
                if (ddx * ddx + ddy * ddy > 36) { last = p; Interlocked.Exchange(ref _lastMoveTick, Environment.TickCount64); } // still travelling
                if ((GetAsyncKeyState(vk) & 0x8000) == 0) { Interlocked.CompareExchange(ref _liftTick, Environment.TickCount64, 0); break; }
            }
        }) { IsBackground = true, Priority = ThreadPriority.AboveNormal, Name = "home bar" }.Start();
    }

    void Track()
    {
        if (!_down) { _track.Stop(); return; }
        var c = Cursor();
        _pill.RenderTransform = new TranslateTransform(0, Math.Clamp((c.Y - _start.Y) * 0.25, -14, 0)); // pill follows a little
    }

    void End(bool act)
    {
        Track();
        _track.Stop();
        _down = false;
        _polling = false;
        var p = Cursor();
        double dx = p.X - _start.X, dy = p.Y - _start.Y, lift = Interlocked.Read(ref _liftTick),
               ms = (lift != 0 ? lift : Environment.TickCount64) - Interlocked.Read(ref _lastMoveTick); // how long the finger rested before lifting
        _pill.RenderTransform = null;
        Mouse.Capture(null);
        Place();
        // act after the release has fully settled, so nothing else grabs focus back
        if (act) _win.Dispatcher.BeginInvoke(() => Decide(dx, dy, ms), DispatcherPriority.Background);
    }

    void Place()
    {
        var (b, _, scale) = Native.PrimaryMonitor();
        _win.Height = H; _win.Width = W;
        _win.Left = b.Left / scale + (b.Width / scale - W) / 2;
        _win.Top = b.Top / scale + b.Height / scale - H;
    }

    void SetPill(bool dark)
    {
        _darkPill = dark;
        _pill.Fill = new SolidColorBrush(dark ? Color.FromArgb(0xE6, 0x1C, 0x1C, 0x1E) : Color.FromArgb(0xF0, 0xFF, 0xFF, 0xFF));
    }

    /// <summary>Average a few screen pixels just above the pill and pick the contrasting colour.</summary>
    void UpdateContrast()
    {
        if (_down) return;
        var (b, _, scale) = Native.PrimaryMonitor();
        int y = b.Bottom - (int)((H + 3) * scale), cx = (b.Left + b.Right) / 2;
        IntPtr dc = GetDC(IntPtr.Zero);
        if (dc == IntPtr.Zero) return;
        double lum = 0; int n = 0;
        try
        {
            for (int dx = -90; dx <= 90; dx += 30)
            {
                uint c = GetPixel(dc, cx + (int)(dx * scale), y);
                if (c == 0xFFFFFFFF) continue; // CLR_INVALID
                lum += 0.2126 * (c & 0xFF) + 0.7152 * ((c >> 8) & 0xFF) + 0.0722 * ((c >> 16) & 0xFF); n++;
            }
        }
        finally { ReleaseDC(IntPtr.Zero, dc); }
        if (n == 0) return;
        bool dark = lum / n > 140;
        if (dark != _darkPill) SetPill(dark);
    }

    void Decide(double dx, double dy, double ms)
    {
        if (Settings.Current.DebugPager) Log.Info($"home bar: dx={dx:0} dy={dy:0} rest={ms:0}ms at {DateTime.Now:HH:mm:ss.fff}");
        if (Math.Abs(dx) > 70 && Math.Abs(dx) > Math.Abs(dy) * 1.3) { SwitchApp(dx > 0); return; }
        // iPadOS rules: lift while still moving = home; rest the finger first = app switcher (far) or Dock (short)
        if (dy > -25) return;                                      // a tap: nothing
        bool rested = ms > 180;
        if (!rested && dy < -100) { _shell.GoHome(); return; }
        if (rested && dy < -110) { _shell.ShowMissionControl(); return; }
        _shell.PeekDock();
    }

    /// <summary>Swipe right → the app used before this one; swipe left → the one used longest ago (cycles).</summary>
    static void SwitchApp(bool previous)
    {
        // all apps, also those left by going home (minimised), most recent first
        var apps = WindowTracker.GetAppWindows()
            .GroupBy(w => w.GroupKey).Select(g => g.First()).ToList();
        if (apps.Count > 0) AppSnapshots.Capture(apps[0].Hwnd);
        if (apps.Count < 2) return;
        var target = previous ? apps[1] : apps[^1];
        WindowTracker.Activate(target.Hwnd);
    }

    public void Show()
    {
        if (!_down) Place();
        if (!_win.IsVisible) _win.Show();
        WinChrome.ToTop(_win);
        UpdateContrast();
        _contrast.Start();
    }

    public void Hide() { _contrast.Stop(); if (_win.IsVisible) _win.Hide(); }
    public void Close() { _contrast.Stop(); _win.Close(); }
    public bool IsVisible => _win.IsVisible;
}
