using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Macify.UI;

/// <summary>
/// macOS-style paging from a touchpad: a two-finger swipe drags the pages under your fingers and lets go into
/// the next page (or springs back), like Launchpad. A mouse wheel notch flips one page.
/// WPF never sees horizontal scrolling (WM_MOUSEHWHEEL), so this reads it from the window procedure.
/// </summary>
public sealed class WheelPager
{
    const int WM_MOUSEHWHEEL = 0x020E;
    readonly Window _win;
    readonly Func<int> _page, _pages;
    readonly Action<double> _drag;    // live offset in DIPs (positive = towards the next page)
    readonly Action<int> _go;         // settle on this page (animated)
    readonly Func<bool> _enabled;
    readonly bool _vertical;
    readonly DispatcherTimer _settle;
    double _offset;
    bool _locked;                     // a page was committed: swallow the rest of this swipe (inertia)
    long _lastNotch;

    public WheelPager(Window win, Func<int> page, Func<int> pages, Action<double> drag, Action<int> go, Func<bool>? enabled = null, bool vertical = true)
    {
        _win = win; _page = page; _pages = pages; _drag = drag; _go = go; _enabled = enabled ?? (() => true); _vertical = vertical;
        _settle = new DispatcherTimer(TimeSpan.FromMilliseconds(110), DispatcherPriority.Input, (_, _) => Settle(), win.Dispatcher) { IsEnabled = false };
        if (win.IsInitialized && new WindowInteropHelper(win).Handle != IntPtr.Zero) Hook();
        else win.SourceInitialized += (_, _) => Hook();
        if (vertical) win.PreviewMouseWheel += (_, e) => { if (_enabled() && Feed(-e.Delta)) e.Handled = true; };
    }

    void Hook() => HwndSource.FromHwnd(new WindowInteropHelper(_win).Handle)?.AddHook(WndProc);

    IntPtr WndProc(IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled)
    {
        if (msg == WM_MOUSEHWHEEL && _enabled())
        {
            int delta = (short)((w.ToInt64() >> 16) & 0xFFFF);
            if (Feed(delta)) handled = true;
        }
        return IntPtr.Zero;
    }

    /// <summary>Positive delta = towards the next page.</summary>
    bool Feed(int delta)
    {
        if (delta == 0) return false;
        if (Macify.Core.Settings.Current.DebugPager) Macify.Core.Log.Info($"pager {delta} off={_offset:0} locked={_locked} page={_page()}");
        // a real wheel sends whole notches (multiples of 120): one notch, one page
        if (delta % 120 == 0 && !_settle.IsEnabled && _offset == 0)
        {
            if (Environment.TickCount64 - _lastNotch < 300) return true;
            _lastNotch = Environment.TickCount64;
            _go(Math.Clamp(_page() + Math.Sign(delta), 0, _pages() - 1));
            return true;
        }
        // touchpad: follow the fingers
        _settle.Stop(); _settle.Start();
        if (_locked) return true;
        _offset += delta;
        double w = _win.ActualWidth > 0 ? _win.ActualWidth : _win.Width;
        bool atEnd = (_page() == 0 && _offset < 0) || (_page() >= _pages() - 1 && _offset > 0);
        _drag(atEnd ? _offset * 0.3 : _offset);
        // far enough: commit now, and ignore the inertia that follows
        if (!atEnd && Math.Abs(_offset) > w * 0.42) Commit(Math.Sign(_offset));
        return true;
    }

    void Commit(int dir)
    {
        if (Macify.Core.Settings.Current.DebugPager) Macify.Core.Log.Info($"pager commit {dir}");
        _locked = true;
        _offset = 0;
        _go(Math.Clamp(_page() + dir, 0, _pages() - 1));
    }

    void Settle()
    {
        _settle.Stop();
        if (!_locked)
        {
            double w = _win.ActualWidth > 0 ? _win.ActualWidth : _win.Width;
            bool atEnd = (_page() == 0 && _offset < 0) || (_page() >= _pages() - 1 && _offset > 0);
            int dir = !atEnd && Math.Abs(_offset) > w * 0.12 ? Math.Sign(_offset) : 0;
            if (Macify.Core.Settings.Current.DebugPager) Macify.Core.Log.Info($"pager settle {dir} off={_offset:0}");
            _go(Math.Clamp(_page() + dir, 0, _pages() - 1));
        }
        _offset = 0;
        _locked = false;
    }
}
