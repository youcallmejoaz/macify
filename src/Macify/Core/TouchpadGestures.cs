using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using Microsoft.Win32;

namespace Macify.Core;

/// <summary>
/// macOS trackpad gestures on a Windows Precision Touchpad. Windows' own 3/4-finger swipes are switched off (and backed
/// up); Macify reads the fingers itself through Raw Input and runs the Mac action:
///   3 or 4 fingers up → Mission Control · down → App Exposé · left/right → next/previous desktop
///   4-finger pinch → Launchpad · 4-finger spread → show desktop
/// Cost: Windows only sends touchpad data while fingers are on the pad, and 1–2 finger frames return immediately.
/// </summary>
public sealed class TouchpadGestures : IDisposable
{
    const string PtpKey = @"Software\Microsoft\Windows\CurrentVersion\PrecisionTouchPad";
    const int WM_INPUT = 0x00FF;
    const uint RID_INPUT = 0x10000003, RIDI_PREPARSEDDATA = 0x20000005, RIDEV_INPUTSINK = 0x100, RIDEV_REMOVE = 0x1, RIM_TYPEHID = 2;
    const int HIDP_STATUS_SUCCESS = 0x00110000;
    const ushort PageGeneric = 0x01, PageDigitizer = 0x0D, UsageX = 0x30, UsageY = 0x31, UsageTip = 0x42, UsageContactId = 0x51, UsageContactCount = 0x54;

    public event Action<string>? Gesture;

    HwndSource? _source;
    bool _registered;
    readonly Dictionary<IntPtr, Device?> _devices = new();

    sealed class Device
    {
        public IntPtr Preparsed;
        public List<ushort> Fingers = new();   // link collections that hold one finger each
        public ushort CountLink;
        public bool HasCount;
        public double XRange = 1, YRange = 1;
        public int UsageListLen;
    }

    /// <summary>True if a Precision Touchpad is attached.</summary>
    public static bool HasTouchpad()
    {
        try
        {
            uint n = 0, size = (uint)Marshal.SizeOf<RAWINPUTDEVICELIST>();
            GetRawInputDeviceList(null, ref n, size);
            if (n == 0) return false;
            var list = new RAWINPUTDEVICELIST[n];
            if (GetRawInputDeviceList(list, ref n, size) == unchecked((uint)-1)) return false;
            foreach (var d in list)
            {
                if (d.dwType != RIM_TYPEHID) continue;
                var info = new RID_DEVICE_INFO { cbSize = (uint)Marshal.SizeOf<RID_DEVICE_INFO>() };
                uint cb = info.cbSize;
                if (GetRawInputDeviceInfo(d.hDevice, 0x2000000b /*RIDI_DEVICEINFO*/, ref info, ref cb) == unchecked((uint)-1)) continue;
                if (info.dwType == RIM_TYPEHID && info.hid.usUsagePage == PageDigitizer && info.hid.usUsage == 0x05) return true;
            }
        }
        catch { }
        return false;
    }

    public void Start(HwndSource window)
    {
        if (_registered) return;
        if (!HasTouchpad()) { Log.Info("gestures: no precision touchpad"); return; }
        _source = window;
        var rid = new[] { new RAWINPUTDEVICE { usUsagePage = PageDigitizer, usUsage = 0x05, dwFlags = RIDEV_INPUTSINK, hwndTarget = window.Handle } };
        if (!RegisterRawInputDevices(rid, 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>()))
        {
            Log.Info("gestures: raw input registration failed " + Marshal.GetLastWin32Error());
            return;
        }
        window.AddHook(WndProc);
        _registered = true;
        DisableWindowsGestures();
    }

    public void Stop()
    {
        if (_registered && _source != null)
        {
            var rid = new[] { new RAWINPUTDEVICE { usUsagePage = PageDigitizer, usUsage = 0x05, dwFlags = RIDEV_REMOVE, hwndTarget = IntPtr.Zero } };
            RegisterRawInputDevices(rid, 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
            _source.RemoveHook(WndProc);
        }
        _registered = false;
        RestoreWindowsGestures();
        foreach (var d in _devices.Values) if (d != null) Marshal.FreeHGlobal(d.Preparsed);
        _devices.Clear();
    }

    public void Dispose() => Stop();

    // ------------------------------------------------------------------ Windows' own gestures off / back on
    static void DisableWindowsGestures()
    {
        try
        {
            var s = Settings.Current;
            using var k = Registry.CurrentUser.CreateSubKey(PtpKey, true);
            if (!s.GestureBackupSaved)
            {
                s.GestureBackup3 = k.GetValue("ThreeFingerSlideEnabled") is int a ? a : -1;
                s.GestureBackup4 = k.GetValue("FourFingerSlideEnabled") is int b ? b : -1;
                s.GestureBackupSaved = true;
                Settings.Save();
            }
            k.SetValue("ThreeFingerSlideEnabled", 0, RegistryValueKind.DWord);
            k.SetValue("FourFingerSlideEnabled", 0, RegistryValueKind.DWord);
        }
        catch (Exception ex) { Log.Error("gestures off", ex); }
    }

    public static void RestoreWindowsGestures()
    {
        try
        {
            var s = Settings.Current;
            if (!s.GestureBackupSaved) return;
            using var k = Registry.CurrentUser.CreateSubKey(PtpKey, true);
            void Put(string name, int v) { if (v < 0) k.DeleteValue(name, false); else k.SetValue(name, v, RegistryValueKind.DWord); }
            Put("ThreeFingerSlideEnabled", s.GestureBackup3);
            Put("FourFingerSlideEnabled", s.GestureBackup4);
            s.GestureBackupSaved = false;
            Settings.Save();
        }
        catch (Exception ex) { Log.Error("gestures restore", ex); }
    }

    // ------------------------------------------------------------------ raw input
    byte[] _buf = new byte[512], _report = Array.Empty<byte>();
    ushort[] _usages = new ushort[16];

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr w, IntPtr l, ref bool handled)
    {
        if (msg != WM_INPUT) return IntPtr.Zero;
        try { Read(l); } catch (Exception ex) { Log.Error("gesture input", ex); }
        return IntPtr.Zero; // let DefWindowProc clean up
    }

    void Read(IntPtr hRaw)
    {
        int headerSize = Marshal.SizeOf<RAWINPUTHEADER>();
        uint size = 0;
        GetRawInputData(hRaw, RID_INPUT, IntPtr.Zero, ref size, (uint)headerSize);
        if (size == 0) return;
        if (_buf.Length < size) _buf = new byte[size];
        var h = GCHandle.Alloc(_buf, GCHandleType.Pinned);
        try
        {
            if (GetRawInputData(hRaw, RID_INPUT, h.AddrOfPinnedObject(), ref size, (uint)headerSize) != size) return;
            var header = Marshal.PtrToStructure<RAWINPUTHEADER>(h.AddrOfPinnedObject());
            if (header.dwType != RIM_TYPEHID) return;
            var dev = GetDevice(header.hDevice);
            if (dev == null) return;
            int sizeHid = BitConverter.ToInt32(_buf, headerSize);
            int count = BitConverter.ToInt32(_buf, headerSize + 4);
            int offset = headerSize + 8;
            if (_report.Length != sizeHid) _report = new byte[sizeHid];
            for (int i = 0; i < count; i++)
            {
                Buffer.BlockCopy(_buf, offset + i * sizeHid, _report, 0, sizeHid);
                OnReport(dev, _report);
            }
        }
        finally { h.Free(); }
    }

    Device? GetDevice(IntPtr hDevice)
    {
        if (_devices.TryGetValue(hDevice, out var d)) return d;
        d = null;
        try
        {
            uint size = 0;
            GetRawInputDeviceInfo(hDevice, RIDI_PREPARSEDDATA, IntPtr.Zero, ref size);
            if (size > 0)
            {
                IntPtr pp = Marshal.AllocHGlobal((int)size);
                GetRawInputDeviceInfo(hDevice, RIDI_PREPARSEDDATA, pp, ref size);
                var caps = new byte[64];
                if (HidP_GetCaps(pp, caps) == HIDP_STATUS_SUCCESS)
                {
                    ushort nValue = BitConverter.ToUInt16(caps, 48);
                    var vcaps = new byte[72 * Math.Max(1, (int)nValue)];
                    if (HidP_GetValueCaps(0, vcaps, ref nValue, pp) == HIDP_STATUS_SUCCESS)
                    {
                        var dev = new Device { Preparsed = pp };
                        for (int i = 0; i < nValue; i++)
                        {
                            int o = i * 72;
                            ushort page = BitConverter.ToUInt16(vcaps, o);
                            ushort link = BitConverter.ToUInt16(vcaps, o + 6);
                            bool isRange = vcaps[o + 12] != 0;
                            int lmin = BitConverter.ToInt32(vcaps, o + 40), lmax = BitConverter.ToInt32(vcaps, o + 44);
                            ushort usage = BitConverter.ToUInt16(vcaps, o + 56);
                            if (isRange) continue;
                            if (page == PageGeneric && usage == UsageX) { if (!dev.Fingers.Contains(link)) dev.Fingers.Add(link); dev.XRange = Math.Max(1, lmax - lmin); }
                            else if (page == PageGeneric && usage == UsageY) dev.YRange = Math.Max(1, lmax - lmin);
                            else if (page == PageDigitizer && usage == UsageContactCount) { dev.CountLink = link; dev.HasCount = true; }
                        }
                        dev.UsageListLen = (int)Math.Max(8, HidP_MaxUsageListLength(0, PageDigitizer, pp));
                        if (dev.Fingers.Count > 0 && dev.HasCount) d = dev;
                    }
                }
                if (d == null) Marshal.FreeHGlobal(pp);
            }
        }
        catch (Exception ex) { Log.Error("gesture device", ex); }
        _devices[hDevice] = d;
        if (d == null)
        {
            Log.Info("gestures: touchpad report format not understood, giving gestures back to Windows");
            RestoreWindowsGestures();
        }
        return d;
    }

    // ------------------------------------------------------------------ frames (handles "hybrid" reporting, where one frame spans several reports)
    struct Contact { public bool Tip; public double X, Y; }
    readonly Dictionary<uint, Contact> _frame = new();
    int _expected, _received;
    long _lastTicks;

    void OnReport(Device d, byte[] report)
    {
        uint len = (uint)report.Length;
        if (HidP_GetUsageValue(0, PageDigitizer, d.CountLink, UsageContactCount, out uint count, d.Preparsed, report, len) != HIDP_STATUS_SUCCESS) return;

        long now = Environment.TickCount64;
        if (now - _lastTicks > 250) { _active = false; _expected = 0; } // stale state after a pause
        _lastTicks = now;

        if (count > 0)
        {
            // cheapest path: ordinary 1–2 finger use with no gesture in progress
            if (count < 3 && !_active) { _expected = 0; return; }
            _expected = (int)count; _received = 0; _frame.Clear();
        }
        if (_expected == 0) return;

        if (_usages.Length < d.UsageListLen) _usages = new ushort[d.UsageListLen];
        var usages = _usages;
        int take = Math.Min(d.Fingers.Count, _expected - _received);
        for (int i = 0; i < take; i++)
        {
            ushort link = d.Fingers[i];
            uint n = (uint)usages.Length;
            bool tip = HidP_GetUsages(0, PageDigitizer, link, usages, ref n, d.Preparsed, report, len) == HIDP_STATUS_SUCCESS
                       && Array.IndexOf(usages, UsageTip, 0, (int)n) >= 0;
            HidP_GetUsageValue(0, PageDigitizer, link, UsageContactId, out uint id, d.Preparsed, report, len);
            HidP_GetUsageValue(0, PageGeneric, link, UsageX, out uint x, d.Preparsed, report, len);
            HidP_GetUsageValue(0, PageGeneric, link, UsageY, out uint y, d.Preparsed, report, len);
            _frame[id] = new Contact { Tip = tip, X = x / d.XRange, Y = y / d.YRange };
        }
        _received += take;
        if (_received >= _expected) { Frame(d); _expected = 0; _received = 0; }
    }

    // ------------------------------------------------------------------ gesture recognition
    bool _active, _fired;
    int _fingers;
    double _sx, _sy, _sSpread;
    long _startTicks;

    void Frame(Device d)
    {
        var pts = _frame.Values.Where(c => c.Tip).ToList();
        int n = pts.Count;
        if (!_active)
        {
            if (n >= 3) Begin(pts, d);
            return;
        }
        if (n == 0) { _active = false; return; }
        // a 4th finger landing just after the first three: treat it as a 4-finger gesture
        if (n > _fingers && !_fired && Environment.TickCount64 - _startTicks < 180) { Begin(pts, d); return; }
        if (_fired || n != _fingers) return;

        var (cx, cy, spread) = Measure(pts, d);
        double dx = cx - _sx, dy = cy - _sy;
        double ratio = _sSpread > 0 ? spread / _sSpread : 1;

        if (_fingers >= 4)
        {
            if (ratio < 0.62) { Fire("Launchpad"); return; }
            if (ratio > 1.55) { Fire("ShowDesktop"); return; }
            if (ratio < 0.82 || ratio > 1.22) return; // fingers converging/spreading: not a swipe
        }
        const double swipe = 0.13;
        if (Math.Abs(dy) > swipe && Math.Abs(dy) > Math.Abs(dx) * 1.2) Fire(dy < 0 ? "MissionControl" : "AppExpose");
        else if (Math.Abs(dx) > swipe * 1.15 && Math.Abs(dx) > Math.Abs(dy) * 1.2) Fire(dx < 0 ? "DesktopRight" : "DesktopLeft");
    }

    void Begin(List<Contact> pts, Device d)
    {
        _active = true; _fired = false; _fingers = pts.Count; _startTicks = Environment.TickCount64;
        (_sx, _sy, _sSpread) = Measure(pts, d);
    }

    static (double cx, double cy, double spread) Measure(List<Contact> pts, Device d)
    {
        double cx = pts.Average(p => p.X), cy = pts.Average(p => p.Y);
        // spread in physical-ish units (x and y logical units are usually the same resolution)
        double aspect = d.YRange / d.XRange;
        double spread = pts.Average(p => Math.Sqrt(Math.Pow(p.X - cx, 2) + Math.Pow((p.Y - cy) * aspect, 2)));
        return (cx, cy, spread);
    }

    void Fire(string action)
    {
        _fired = true;
        Gesture?.Invoke(action);
    }

    // ------------------------------------------------------------------ interop
    [StructLayout(LayoutKind.Sequential)] struct RAWINPUTDEVICE { public ushort usUsagePage, usUsage; public uint dwFlags; public IntPtr hwndTarget; }
    [StructLayout(LayoutKind.Sequential)] struct RAWINPUTHEADER { public uint dwType, dwSize; public IntPtr hDevice, wParam; }
    [StructLayout(LayoutKind.Sequential)] struct RAWINPUTDEVICELIST { public IntPtr hDevice; public uint dwType; }
    [StructLayout(LayoutKind.Sequential)] struct RID_DEVICE_INFO_HID { public uint dwVendorId, dwProductId, dwVersionNumber; public ushort usUsagePage, usUsage; }
    [StructLayout(LayoutKind.Explicit)]
    struct RID_DEVICE_INFO
    {
        [FieldOffset(0)] public uint cbSize;
        [FieldOffset(4)] public uint dwType;
        [FieldOffset(8)] public RID_DEVICE_INFO_HID hid;
        [FieldOffset(8)] public ulong pad0; [FieldOffset(16)] public ulong pad1; [FieldOffset(24)] public ulong pad2;
    }

    [DllImport("user32.dll", SetLastError = true)] static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] devices, uint count, uint size);
    [DllImport("user32.dll")] static extern uint GetRawInputData(IntPtr hRawInput, uint command, IntPtr data, ref uint size, uint headerSize);
    [DllImport("user32.dll")] static extern uint GetRawInputDeviceInfo(IntPtr hDevice, uint command, IntPtr data, ref uint size);
    [DllImport("user32.dll", EntryPoint = "GetRawInputDeviceInfoW")] static extern uint GetRawInputDeviceInfo(IntPtr hDevice, uint command, ref RID_DEVICE_INFO data, ref uint size);
    [DllImport("user32.dll")] static extern uint GetRawInputDeviceList([In, Out] RAWINPUTDEVICELIST[]? list, ref uint count, uint size);
    [DllImport("hid.dll")] static extern int HidP_GetCaps(IntPtr preparsed, byte[] caps);
    [DllImport("hid.dll")] static extern int HidP_GetValueCaps(int reportType, byte[] valueCaps, ref ushort length, IntPtr preparsed);
    [DllImport("hid.dll")] static extern int HidP_GetUsageValue(int reportType, ushort usagePage, ushort link, ushort usage, out uint value, IntPtr preparsed, byte[] report, uint reportLength);
    [DllImport("hid.dll")] static extern int HidP_GetUsages(int reportType, ushort usagePage, ushort link, [In, Out] ushort[] usageList, ref uint usageLength, IntPtr preparsed, byte[] report, uint reportLength);
    [DllImport("hid.dll")] static extern uint HidP_MaxUsageListLength(int reportType, ushort usagePage, IntPtr preparsed);
}
