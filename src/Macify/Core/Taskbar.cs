using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace Macify.Core;

/// <summary>Hides the Windows taskbar (and restores it exactly as it was on exit).</summary>
public static class Taskbar
{
    static DispatcherTimer? _timer;
    static bool _hidden;
    static DateTime _peekUntil = DateTime.MinValue;

    static Native.APPBARDATA Abd(IntPtr h) => new() { cbSize = Marshal.SizeOf<Native.APPBARDATA>(), hWnd = h };

    static IntPtr Tray => Native.FindWindow("Shell_TrayWnd", null);

    public static void Hide()
    {
        if (_hidden) return;
        IntPtr tray = Tray;
        if (tray == IntPtr.Zero) return;
        var s = Settings.Current;
        var abd = Abd(tray);
        int state = Native.SHAppBarMessage(Native.ABM_GETSTATE, ref abd).ToInt32();
        if (s.TaskbarStateBackup < 0) { s.TaskbarStateBackup = state; Settings.Save(); }
        // Auto-hide frees the space the taskbar reserves; SW_HIDE removes the 2px sliver it leaves behind.
        abd.lParam = new IntPtr(Native.ABS_AUTOHIDE);
        Native.SHAppBarMessage(Native.ABM_SETSTATE, ref abd);
        SetVisible(false);
        _hidden = true;
        _timer ??= new DispatcherTimer(TimeSpan.FromSeconds(1.5), DispatcherPriority.Background, (_, _) => Enforce(), Dispatcher.CurrentDispatcher);
        _timer.Start();
    }

    public static void Restore()
    {
        _timer?.Stop();
        IntPtr tray = Tray;
        if (tray == IntPtr.Zero) return;
        SetVisible(true);
        var s = Settings.Current;
        if (s.TaskbarStateBackup >= 0)
        {
            var abd = Abd(tray);
            abd.lParam = new IntPtr(s.TaskbarStateBackup);
            Native.SHAppBarMessage(Native.ABM_SETSTATE, ref abd);
            s.TaskbarStateBackup = -1;
            Settings.Save();
        }
        _hidden = false;
    }

    static void SetVisible(bool visible)
    {
        foreach (var cls in new[] { "Shell_TrayWnd", "Shell_SecondaryTrayWnd" })
        {
            IntPtr h = IntPtr.Zero;
            while ((h = Native.FindWindowEx(IntPtr.Zero, h, cls, null)) != IntPtr.Zero)
                Native.ShowWindow(h, visible ? Native.SW_SHOWNA : Native.SW_HIDE);
        }
    }

    /// <summary>Explorer re-shows the taskbar after Start opens or Explorer restarts; put it back unless the user is using it.</summary>
    static void Enforce()
    {
        if (!_hidden || DateTime.Now < _peekUntil) return;
        IntPtr fg = Native.GetForegroundWindow();
        string cls = fg == IntPtr.Zero ? "" : Native.GetClass(fg);
        if (cls is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Windows.UI.Core.CoreWindow" or "NotifyIconOverflowWindow"
            or "TopLevelWindowForOverflowXamlIsland" or "Xaml_WindowedPopupClass" or "XamlExplorerHostIslandWindow") return;
        IntPtr tray = Tray;
        if (tray != IntPtr.Zero && Native.IsWindowVisible(tray)) SetVisible(false);
    }

    /// <summary>Temporarily show the taskbar with keyboard focus in the system tray (Win+B) so tray icons stay reachable.</summary>
    public static async void PeekTray()
    {
        _peekUntil = DateTime.Now.AddSeconds(8);
        SetVisible(true);
        await Task.Delay(60);
        Native.Chord(0x5B /*LWin*/, 0x42 /*B*/);
        await Task.Delay(150);
        Native.Send(Native.Key(0x0D, false), Native.Key(0x0D, true)); // Enter opens the overflow flyout
    }
}
