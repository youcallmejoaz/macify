using System;
using System.Runtime.InteropServices;

namespace Macify.Core;

/// <summary>
/// Is the PC being used as a tablet? On a 360° convertible, Windows reports "slate" posture when the screen is folded
/// back, and broadcasts WM_SETTINGCHANGE("ConvertibleSlateMode") every time it changes, so no polling is needed.
/// </summary>
public static class TabletMode
{
    const int SM_CONVERTIBLESLATEMODE = 0x2003, SM_MAXIMUMTOUCHES = 95;
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);

    public static bool HasTouch => GetSystemMetrics(SM_MAXIMUMTOUCHES) > 0;

    /// <summary>True when folded into tablet posture (0 = slate, non-zero = laptop).</summary>
    public static bool IsSlate => HasTouch && GetSystemMetrics(SM_CONVERTIBLESLATEMODE) == 0;

    /// <summary>Should the iPad layout be on, given the setting (Auto / On / Off)?</summary>
    public static bool Wanted => Settings.Current.TabletUI switch
    {
        "On" => true,
        "Off" => false,
        _ => IsSlate,
    };

    public static bool IsSlateChangeMessage(IntPtr lParam)
    {
        if (lParam == IntPtr.Zero) return false;
        try { return Marshal.PtrToStringUni(lParam) == "ConvertibleSlateMode"; } catch { return false; }
    }

    /// <summary>iPad apps are full screen: maximise a normal resizable app window.</summary>
    public static void MaximizeIfApp(IntPtr h)
    {
        if (h == IntPtr.Zero || !WindowTracker.IsAppWindow(h) || Native.IsZoomed(h) || Native.IsIconic(h)) return;
        long style = Native.GetWindowLongPtr(h, Native.GWL_STYLE).ToInt64();
        const long WS_MAXIMIZEBOX = 0x00010000, WS_THICKFRAME = 0x00040000;
        if ((style & WS_MAXIMIZEBOX) == 0 || (style & WS_THICKFRAME) == 0) return; // dialogs and fixed-size windows stay as they are
        Native.ShowWindowAsync(h, 3 /*SW_MAXIMIZE*/);
    }
}
