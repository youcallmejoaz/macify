using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace Macify.Core;

public sealed class AppWindow
{
    public IntPtr Hwnd { get; init; }
    public string Title { get; set; } = "";
    public string ExePath { get; init; } = "";
    public string? Aumid { get; init; }
    public uint Pid { get; init; }
    public bool Minimized => Native.IsIconic(Hwnd);
    public bool IsStoreApp => ExePath.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase)
                            || ExePath.EndsWith("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase);
    /// <summary>Key used to group windows into one Dock icon.</summary>
    public string GroupKey => IsStoreApp && !string.IsNullOrEmpty(Aumid) ? "aumid:" + Aumid!.ToLowerInvariant() : ExePath.ToLowerInvariant();
}

/// <summary>
/// Enumerates top-level app windows (the set Alt-Tab shows). Per-window facts that are expensive to look up
/// (process path, AppUserModelID) are cached per window handle, so re-enumerating is just a few cheap user32 calls.
/// </summary>
public static class WindowTracker
{
    static readonly uint OwnPid = (uint)Environment.ProcessId;
    static readonly HashSet<string> IgnoredClasses = new(StringComparer.Ordinal)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Windows.UI.Core.CoreWindow",
        "NotifyIconOverflowWindow", "TopLevelWindowForOverflowXamlIsland", "XamlExplorerHostIslandWindow",
    };

    sealed class Info { public string Exe = ""; public string? Aumid; public uint Pid; public bool Resolved; }
    static readonly Dictionary<IntPtr, Info> Cache = new();
    static readonly Dictionary<string, string> NameCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Last foreground window that does not belong to Macify.</summary>
    public static IntPtr LastExternalForeground { get; private set; }

    public static bool IsOwn(IntPtr h)
    {
        Native.GetWindowThreadProcessId(h, out uint pid);
        return pid == OwnPid;
    }

    public static void NoteForeground(IntPtr h)
    {
        if (h == IntPtr.Zero || IsOwn(h)) return;
        if (IsAppWindow(h)) LastExternalForeground = h;
        else if (Native.GetClass(h) is "Progman" or "WorkerW") LastExternalForeground = IntPtr.Zero;
    }

    public static bool Forget(IntPtr h) => Cache.Remove(h);

    public static bool IsAppWindow(IntPtr h)
    {
        if (!Native.IsWindowVisible(h)) return false;
        long ex = Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE).ToInt64();
        bool appWindow = (ex & Native.WS_EX_APPWINDOW) != 0;
        if (!appWindow)
        {
            if ((ex & (Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE)) != 0) return false;
            if (Native.GetWindow(h, Native.GW_OWNER) != IntPtr.Zero) return false;
        }
        if (Native.GetWindowTextLength(h) == 0) return false;
        if (Native.IsCloaked(h)) return false;
        if (IgnoredClasses.Contains(Native.GetClass(h))) return false;
        return true;
    }

    static Info Resolve(IntPtr h)
    {
        if (Cache.TryGetValue(h, out var info) && info.Resolved) return info;
        info = new Info();
        Native.GetWindowThreadProcessId(h, out uint pid);
        info.Pid = pid;
        info.Exe = Native.GetProcessPath(pid) ?? "";
        info.Aumid = GetWindowAumid(h);
        if (info.Exe.EndsWith("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase))
        {
            // UWP: the real process lives in a child CoreWindow, which may not exist yet while the app starts.
            string? real = null;
            Native.EnumChildWindows(h, (c, _) =>
            {
                Native.GetWindowThreadProcessId(c, out uint cpid);
                if (cpid != pid) { real = Native.GetProcessPath(cpid); return false; }
                return true;
            }, IntPtr.Zero);
            if (real != null) { info.Exe = real; info.Resolved = true; }
        }
        else info.Resolved = true;
        Cache[h] = info;
        return info;
    }

    static AppWindow Make(IntPtr h)
    {
        var i = Resolve(h);
        return new AppWindow { Hwnd = h, Title = Native.GetText(h), ExePath = i.Exe, Aumid = i.Aumid, Pid = i.Pid };
    }

    /// <summary>All app windows in Z-order (front-most first).</summary>
    public static List<AppWindow> GetAppWindows()
    {
        var list = new List<AppWindow>();
        var alive = new HashSet<IntPtr>();
        Native.EnumWindows((h, _) =>
        {
            try
            {
                if (!IsAppWindow(h) || IsOwn(h)) return true;
                alive.Add(h);
                list.Add(Make(h));
            }
            catch { }
            return true;
        }, IntPtr.Zero);
        if (Cache.Count > alive.Count + 32)
        {
            var dead = new List<IntPtr>();
            foreach (var k in Cache.Keys) if (!alive.Contains(k)) dead.Add(k);
            foreach (var k in dead) Cache.Remove(k);
        }
        return list;
    }

    /// <summary>Describe one window without enumerating everything.</summary>
    public static AppWindow? Describe(IntPtr h)
    {
        if (h == IntPtr.Zero || !Native.IsWindow(h) || IsOwn(h)) return null;
        return Make(h);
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
        // Windows sometimes refuses a background app's request; this is the call Alt+Tab itself uses
        if (Native.GetForegroundWindow() != h && Native.GetAncestor(Native.GetForegroundWindow(), 3 /*GA_ROOTOWNER*/) != h)
            Native.SwitchToThisWindow(h, true);
    }

    public static void Minimize(IntPtr h) => Native.PostMessage(h, Native.WM_SYSCOMMAND, new IntPtr(Native.SC_MINIMIZE), IntPtr.Zero);
    public static void Close(IntPtr h) => Native.PostMessage(h, Native.WM_SYSCOMMAND, new IntPtr(Native.SC_CLOSE), IntPtr.Zero);
    public static void ToggleZoom(IntPtr h) => Native.PostMessage(h, Native.WM_SYSCOMMAND,
        new IntPtr(Native.IsZoomed(h) ? Native.SC_RESTORE : Native.SC_MAXIMIZE), IntPtr.Zero);

    /// <summary>True when the window covers its whole monitor (games, video, presentations).</summary>
    public static bool IsFullscreen(IntPtr h)
    {
        if (h == IntPtr.Zero || !Native.IsWindowVisible(h) || IsOwn(h)) return false;
        string cls = Native.GetClass(h);
        if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd") return false;
        if (!Native.GetWindowRect(h, out var r)) return false;
        var m = Native.MonitorBoundsFor(h);
        return r.Left <= m.Left && r.Top <= m.Top && r.Right >= m.Right && r.Bottom >= m.Bottom;
    }

    /// <summary>Human name for an exe (FileDescription), cached.</summary>
    public static string FriendlyName(string exePath, string fallback = "")
    {
        if (string.IsNullOrEmpty(exePath)) return fallback;
        if (NameCache.TryGetValue(exePath, out var cached)) return cached;
        string name = "";
        try
        {
            var fvi = FileVersionInfo.GetVersionInfo(exePath);
            string? d = fvi.FileDescription?.Trim();
            if (!string.IsNullOrEmpty(d) && d.Length < 40) name = d;
            else if (!string.IsNullOrEmpty(fvi.ProductName) && fvi.ProductName.Length < 40) name = fvi.ProductName.Trim();
        }
        catch { }
        if (name.Length == 0)
        {
            string f = Path.GetFileNameWithoutExtension(exePath);
            name = f.Length > 0 ? char.ToUpper(f[0]) + f[1..] : fallback;
        }
        if (exePath.EndsWith(@"\explorer.exe", StringComparison.OrdinalIgnoreCase)) name = "File Explorer";
        NameCache[exePath] = name;
        return name;
    }

    /// <summary>Display name for an app window: Start-menu name when known, else the exe description.</summary>
    public static string AppName(AppWindow w)
    {
        if (w.IsStoreApp && w.Aumid != null && AppCatalog.FindByAumid(w.Aumid) is { } s) return s.Name;
        if (!w.IsStoreApp && AppCatalog.FindByExe(w.ExePath) is { } a) return a.Name;
        return FriendlyName(w.ExePath, w.Title);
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
