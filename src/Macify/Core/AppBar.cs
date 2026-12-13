using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Macify.Core;

/// <summary>Registers a window as a Windows "app bar" so maximised windows don't cover it (like the taskbar does).</summary>
public sealed class AppBar : IDisposable
{
    readonly Window _window;
    readonly uint _edge;
    readonly uint _callback;
    IntPtr _hwnd;
    bool _registered;
    int _thicknessPx;

    /// <summary>Raised when a full-screen app opens (true) or closes (false) on this monitor.</summary>
    public event Action<bool>? FullscreenChanged;

    public AppBar(Window w, uint edge)
    {
        _window = w;
        _edge = edge;
        _callback = Native.RegisterWindowMessage("MacifyAppBar_" + edge);
    }

    public void Register(int thicknessPx)
    {
        _thicknessPx = thicknessPx;
        _hwnd = new WindowInteropHelper(_window).EnsureHandle();
        if (!_registered)
        {
            var abd = Data();
            abd.uCallbackMessage = _callback;
            Native.SHAppBarMessage(Native.ABM_NEW, ref abd);
            HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);
            _registered = true;
        }
        SetPos();
    }

    /// <summary>Explorer restarted and forgot every app bar: register again from scratch.</summary>
    public void Reattach()
    {
        if (!_registered) return;
        HwndSource.FromHwnd(_hwnd)?.RemoveHook(WndProc);
        _registered = false;
        Register(_thicknessPx);
    }

    public void Unregister()
    {
        if (!_registered) return;
        var abd = Data();
        Native.SHAppBarMessage(Native.ABM_REMOVE, ref abd);
        HwndSource.FromHwnd(_hwnd)?.RemoveHook(WndProc);
        _registered = false;
    }

    Native.APPBARDATA Data() => new() { cbSize = Marshal.SizeOf<Native.APPBARDATA>(), hWnd = _hwnd, uEdge = _edge };

    void SetPos()
    {
        var (bounds, _, _) = Native.PrimaryMonitor();
        var abd = Data();
        abd.rc = bounds;
        if (_edge == Native.ABE_TOP) abd.rc.Bottom = bounds.Top + _thicknessPx;
        else abd.rc.Top = bounds.Bottom - _thicknessPx;
        Native.SHAppBarMessage(Native.ABM_QUERYPOS, ref abd);
        if (_edge == Native.ABE_TOP) abd.rc.Bottom = abd.rc.Top + _thicknessPx;
        else abd.rc.Top = abd.rc.Bottom - _thicknessPx;
        Native.SHAppBarMessage(Native.ABM_SETPOS, ref abd);
    }

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr w, IntPtr l, ref bool handled)
    {
        if (msg == (int)_callback)
        {
            int code = w.ToInt32();
            if (code == Native.ABN_POSCHANGED) SetPos();
            else if (code == Native.ABN_FULLSCREENAPP) FullscreenChanged?.Invoke(l != IntPtr.Zero);
            handled = true;
        }
        return IntPtr.Zero;
    }

    public void Dispose() => Unregister();
}
