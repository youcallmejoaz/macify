using System;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace Macify.Core;

/// <summary>Hides the Windows taskbar (and restores it exactly as it was on exit).</summary>
public static class Taskbar
{
    static DispatcherTimer? _timer;
    static bool _hidden;

    static Native.APPBARDATA Abd(IntPtr h) => new() { cbSize = Marshal.SizeOf<Native.APPBARDATA>(), hWnd = h };

    static IntPtr Tray => Native.FindWindow("Shell_TrayWnd", null);

    public static void Hide()
    {
        if (_hidden) return;
        IntPtr tray = Tray;
        if (tray == IntPtr.Zero) { RetryUntilTaskbarExists(); return; } // at boot Macify can start before the taskbar
        var s = Settings.Current;
        var abd = Abd(tray);
        int state = Native.SHAppBarMessage(Native.ABM_GETSTATE, ref abd).ToInt32();
        if (s.TaskbarStateBackup < 0) { s.TaskbarStateBackup = state; Settings.Save(); }
        // Auto-hide frees the space the taskbar reserves; SW_HIDE removes the 2px sliver it leaves behind.
        abd.lParam = new IntPtr(Native.ABS_AUTOHIDE);
        Native.SHAppBarMessage(Native.ABM_SETSTATE, ref abd);
        SetVisible(false);
        _hidden = true;
        // Explorer re-shows the taskbar after Start closes or Explorer restarts. Shell calls Enforce() when a
        // window is shown; this slow timer is only a safety net.
        _timer ??= new DispatcherTimer(TimeSpan.FromSeconds(4), DispatcherPriority.ApplicationIdle, (_, _) => Enforce(), Dispatcher.CurrentDispatcher);
        _timer.Start();
    }

    static DispatcherTimer? _retry;
    static void RetryUntilTaskbarExists()
    {
        if (_retry != null) return;
        int tries = 0;
        _retry = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, _) =>
        {
            if (Tray != IntPtr.Zero || ++tries > 90) { _retry!.Stop(); _retry = null; if (Tray != IntPtr.Zero && Settings.Current.HideTaskbar) Hide(); }
        }, Dispatcher.CurrentDispatcher);
        _retry.Start();
    }

    /// <summary>Explorer restarted and drew a fresh taskbar: hide it again.</summary>
    public static void OnExplorerRestarted()
    {
        if (!_hidden) return;
        _hidden = false;
        Hide();
    }

    public static void Restore()
    {
        _timer?.Stop();
        _retry?.Stop(); _retry = null;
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
    public static void Enforce()
    {
        if (!_hidden) return;
        IntPtr fg = Native.GetForegroundWindow();
        string cls = fg == IntPtr.Zero ? "" : Native.GetClass(fg);
        if (cls is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Windows.UI.Core.CoreWindow" or "NotifyIconOverflowWindow"
            or "TopLevelWindowForOverflowXamlIsland" or "Xaml_WindowedPopupClass" or "XamlExplorerHostIslandWindow") return;
        IntPtr tray = Tray;
        if (tray != IntPtr.Zero && Native.IsWindowVisible(tray)) SetVisible(false);
    }

    const string AdvKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";

    /// <summary>Tablet mode: turn off Windows' touch-optimised taskbar, whose bottom-edge swipe opens Start and
    /// steals the swipe from Macify's home bar. The old value is kept and put back when tablet mode ends or Macify quits.</summary>
    public static void SetWindowsTouchGestures(bool on)
    {
        try
        {
            var s = Settings.Current;
            using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(AdvKey);
            if (!on)
            {
                if (s.TouchTaskbarBackup == -2) { s.TouchTaskbarBackup = k.GetValue("ExpandableTaskbar") is int v ? v : -1; Settings.Save(); }
                k.SetValue("ExpandableTaskbar", 0, Microsoft.Win32.RegistryValueKind.DWord);
            }
            else
            {
                if (s.TouchTaskbarBackup == -2) return;
                if (s.TouchTaskbarBackup == -1) k.DeleteValue("ExpandableTaskbar", false);
                else k.SetValue("ExpandableTaskbar", s.TouchTaskbarBackup, Microsoft.Win32.RegistryValueKind.DWord);
                s.TouchTaskbarBackup = -2; Settings.Save();
            }
            // tell Explorer to re-read its taskbar settings
            Native.SendMessageTimeout(new IntPtr(0xFFFF), 0x001A, IntPtr.Zero, "TraySettings", 2 /*SMTO_ABORTIFHUNG*/, 300, out _);
        }
        catch (Exception ex) { Log.Error("touch taskbar", ex); }
    }
}
