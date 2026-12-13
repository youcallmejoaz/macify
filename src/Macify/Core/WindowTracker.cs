using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace Macify.Core;

public sealed class AppWindow
{
    public IntPtr Hwnd { get; init; }
    public string Title { get; init; } = "";
    public string ExePath { get; init; } = "";
    public string? Aumid { get; init; }
    public uint Pid { get; init; }
    public bool Minimized => Native.IsIconic(Hwnd);
    /// <summary>Key used to group windows into one Dock icon.</summary>
    public string GroupKey
    {
        get
        {
            bool store = ExePath.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase)
                      || ExePath.EndsWith("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase);
            return store && !string.IsNullOrEmpty(Aumid) ? "aumid:" + Aumid!.ToLowerInvariant() : ExePath.ToLowerInvariant();
        }
    }
}

/// <summary>Enumerates top-level app windows (the same set Alt-Tab shows) and helps activate them.</summary>
public static class WindowTracker
{
    static readonly uint OwnPid = (uint)Environment.ProcessId;
    static readonly HashSet<string> IgnoredClasses = new(StringComparer.Ordinal)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Windows.UI.Core.CoreWindow",
        "NotifyIconOverflowWindow", "TopLevelWindowForOverflowXamlIsland", "XamlExplorerHostIslandWindow",
    };

    /// <summary>Last foreground window that does not belong to Macify.</summary>
    public static IntPtr LastExternalForeground { get; private set; }

    public static void NoteForeground(IntPtr h)
    {
        if (h == IntPtr.Zero) return;
        Native.GetWindowThreadProcessId(h, out uint pid);
        if (pid != OwnPid && IsAppWindow(h)) LastExternalForeground = h;
        else if (pid != OwnPid && Native.GetClass(h) is "Progman" or "WorkerW") LastExternalForeground = IntPtr.Zero;
    }

    public static bool IsAppWindow(IntPtr h)
    {
        if (!Native.IsWindowVisible(h)) return false;
        long ex = Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE).ToInt64();
        bool appWindow = (ex & Native.WS_EX_APPWINDOW) != 0;
        if ((ex & Native.WS_EX_TOOLWINDOW) != 0 && !appWindow) return false;
        if (Native.GetWindow(h, Native.GW_OWNER) != IntPtr.Zero && !appWindow) return false;
        if ((ex & Native.WS_EX_NOACTIVATE) != 0 && !appWindow) return false;
        if (Native.GetWindowTextLength(h) == 0) return false;
        if (Native.IsCloaked(h)) return false;
        if (IgnoredClasses.Contains(Native.GetClass(h))) return false;
        return true;
    }

    /// <summary>All app windows in Z-order (front-most first).</summary>
    public static List<AppWindow> GetAppWindows()
    {
        var list = new List<AppWindow>();
        Native.EnumWindows((h, _) =>
        {
            try
            {
                if (!IsAppWindow(h)) return true;
                Native.GetWindowThreadProcessId(h, out uint pid);
                if (pid == OwnPid) return true;
                string exe = Native.GetProcessPath(pid) ?? "";
                string? aumid = GetWindowAumid(h);
                if (exe.EndsWith("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase))
                {
                    // UWP: real process lives in a child CoreWindow.
                    string? real = null;
                    Native.EnumChildWindows(h, (c, _) =>
                    {
                        Native.GetWindowThreadProcessId(c, out uint cpid);
                        if (cpid != pid) { real = Native.GetProcessPath(cpid); return false; }
                        return true;
                    }, IntPtr.Zero);
                    if (real != null) exe = real;
                }
                list.Add(new AppWindow { Hwnd = h, Title = Native.GetText(h), ExePath = exe, Aumid = aumid, Pid = pid });
            }
            catch { }
            return true;
        }, IntPtr.Zero);
        return list;
    }

    public static AppWindow? Describe(IntPtr h)
    {
        if (h == IntPtr.Zero) return null;
        foreach (var w in GetAppWindows()) if (w.Hwnd == h) return w;
        return null;
    }

    public static void Activate(IntPtr h)
    {
        if (h == IntPtr.Zero) return;
        if (Native.IsIconic(h)) Native.ShowWindow(h, Native.SW_RESTORE);
        IntPtr fg = Native.GetForegroundWindow();
        uint fgThread = Native.GetWindowThreadProcessId(fg, out _);
        uint me = Native.GetCurrentThreadId();
        bool attached = fgThread != me && Native.AttachThreadInput(me, fgThread, true);
        Native.SetForegroundWindow(h);
        Native.BringWindowToTop(h);
        if (attached) Native.AttachThreadInput(me, fgThread, false);
    }

    public static void Minimize(IntPtr h) => Native.PostMessage(h, Native.WM_SYSCOMMAND, new IntPtr(Native.SC_MINIMIZE), IntPtr.Zero);
    public static void Close(IntPtr h) => Native.PostMessage(h, Native.WM_SYSCOMMAND, new IntPtr(Native.SC_CLOSE), IntPtr.Zero);
    public static void ToggleZoom(IntPtr h) => Native.PostMessage(h, Native.WM_SYSCOMMAND,
        new IntPtr(Native.IsZoomed(h) ? Native.SC_RESTORE : Native.SC_MAXIMIZE), IntPtr.Zero);

    /// <summary>True when the window covers its whole monitor (games, video, presentations).</summary>
    public static bool IsFullscreen(IntPtr h)
    {
        if (h == IntPtr.Zero || !Native.IsWindowVisible(h)) return false;
        string cls = Native.GetClass(h);
        if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd") return false;
        Native.GetWindowThreadProcessId(h, out uint pid);
        if (pid == OwnPid) return false;
        if (!Native.GetWindowRect(h, out var r)) return false;
        var m = Native.MonitorBoundsFor(h);
        return r.Left <= m.Left && r.Top <= m.Top && r.Right >= m.Right && r.Bottom >= m.Bottom;
    }

    /// <summary>Human name for an exe (FileDescription), falling back to the file name.</summary>
    public static string FriendlyName(string exePath, string fallback = "")
    {
        if (string.IsNullOrEmpty(exePath)) return fallback;
        try
        {
            var fvi = FileVersionInfo.GetVersionInfo(exePath);
            string? d = fvi.FileDescription?.Trim();
            if (!string.IsNullOrEmpty(d) && d.Length < 40) return d;
            if (!string.IsNullOrEmpty(fvi.ProductName) && fvi.ProductName.Length < 40) return fvi.ProductName.Trim();
        }
        catch { }
        string name = Path.GetFileNameWithoutExtension(exePath);
        return name.Length > 0 ? char.ToUpper(name[0]) + name[1..] : fallback;
    }

    // ---------- AppUserModelID of a window ----------
    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint c);
        [PreserveSig] int GetAt(uint i, out PROPERTYKEY key);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
        [PreserveSig] int SetValue(ref PROPERTYKEY key, ref PROPVARIANT pv);
        [PreserveSig] int Commit();
    }

    [StructLayout(LayoutKind.Sequential)] struct PROPERTYKEY { public Guid fmtid; public uint pid; }

    [StructLayout(LayoutKind.Explicit)]
    struct PROPVARIANT
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public IntPtr ptr;
        [FieldOffset(8)] public long pad1;
        [FieldOffset(16)] public long pad2;
    }

    [DllImport("shell32.dll")] static extern int SHGetPropertyStoreForWindow(IntPtr hwnd, ref Guid iid, out IPropertyStore ps);
    [DllImport("ole32.dll")] static extern int PropVariantClear(ref PROPVARIANT pv);

    public static string? GetWindowAumid(IntPtr hwnd)
    {
        try
        {
            Guid iid = typeof(IPropertyStore).GUID;
            if (SHGetPropertyStoreForWindow(hwnd, ref iid, out var store) != 0 || store == null) return null;
            try
            {
                var key = new PROPERTYKEY { fmtid = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), pid = 5 };
                if (store.GetValue(ref key, out var pv) != 0) return null;
                string? s = pv.vt == 31 /* VT_LPWSTR */ ? Marshal.PtrToStringUni(pv.ptr) : null;
                PropVariantClear(ref pv);
                return string.IsNullOrWhiteSpace(s) ? null : s;
            }
            finally { Marshal.ReleaseComObject(store); }
        }
        catch { return null; }
    }
}
