using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.Devices.Radios;
using Windows.Media.Control;
using Windows.Networking.Connectivity;

namespace Macify.Core;

// ======================= Volume (Core Audio) =======================
public static class Volume
{
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumeratorCom { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int mask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr p);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr p);
        [PreserveSig] int GetChannelCount(out uint c);
        [PreserveSig] int SetMasterVolumeLevel(float level, ref Guid ctx);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid ctx);
        [PreserveSig] int GetMasterVolumeLevel(out float level);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel(uint ch, float level, ref Guid ctx);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint ch, float level, ref Guid ctx);
        [PreserveSig] int GetChannelVolumeLevel(uint ch, out float level);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint ch, out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid ctx);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    static IAudioEndpointVolume? Endpoint()
    {
        try
        {
            var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            if (en.GetDefaultAudioEndpoint(0 /*eRender*/, 1 /*eMultimedia*/, out var dev) != 0 || dev == null) return null;
            Guid iid = typeof(IAudioEndpointVolume).GUID;
            if (dev.Activate(ref iid, 23 /*CLSCTX_ALL*/, IntPtr.Zero, out object o) != 0) return null;
            return (IAudioEndpointVolume)o;
        }
        catch { return null; }
    }

    /// <summary>0..1, or -1 when there's no output device.</summary>
    public static float Get()
    {
        var ep = Endpoint();
        if (ep == null) return -1;
        ep.GetMasterVolumeLevelScalar(out float v);
        return v;
    }

    public static void Set(float v)
    {
        var ep = Endpoint();
        if (ep == null) return;
        Guid g = Guid.Empty;
        ep.SetMasterVolumeLevelScalar(Math.Clamp(v, 0f, 1f), ref g);
        if (v > 0.001f) ep.SetMute(false, ref g);
    }

    public static bool IsMuted()
    {
        var ep = Endpoint();
        if (ep == null) return false;
        ep.GetMute(out bool m);
        return m;
    }

    public static void SetMute(bool mute)
    {
        var ep = Endpoint();
        if (ep == null) return;
        Guid g = Guid.Empty;
        ep.SetMute(mute, ref g);
    }
}

// ======================= Brightness (laptop panel via WMI, external via DDC/CI) =======================
public static class Brightness
{
    [DllImport("dxva2.dll")] static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr hMon, out uint count);
    [DllImport("dxva2.dll")] static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr hMon, uint count, [Out] PHYSICAL_MONITOR[] arr);
    [DllImport("dxva2.dll")] static extern bool DestroyPhysicalMonitors(uint count, PHYSICAL_MONITOR[] arr);
    [DllImport("dxva2.dll")] static extern bool GetMonitorBrightness(IntPtr h, out uint min, out uint cur, out uint max);
    [DllImport("dxva2.dll")] static extern bool SetMonitorBrightness(IntPtr h, uint value);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct PHYSICAL_MONITOR { public IntPtr hPhysicalMonitor; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string desc; }

    /// <summary>0..100, or -1 if the display can't be controlled.</summary>
    public static int Get()
    {
        try
        {
            using var s = new ManagementObjectSearcher("root\\WMI", "SELECT CurrentBrightness FROM WmiMonitorBrightness");
            foreach (ManagementObject o in s.Get()) return Convert.ToInt32(o["CurrentBrightness"]);
        }
        catch { }
        try
        {
            return WithPhysical(h => GetMonitorBrightness(h, out uint min, out uint cur, out uint max) && max > min
                ? (int)((cur - min) * 100 / (max - min)) : -1);
        }
        catch { return -1; }
    }

    public static void Set(int percent)
    {
        percent = Math.Clamp(percent, 0, 100);
        try
        {
            using var s = new ManagementObjectSearcher("root\\WMI", "SELECT * FROM WmiMonitorBrightnessMethods");
            bool any = false;
            foreach (ManagementObject o in s.Get()) { o.InvokeMethod("WmiSetBrightness", new object[] { 1u, (byte)percent }); any = true; }
            if (any) return;
        }
        catch { }
        try
        {
            WithPhysical(h =>
            {
                if (GetMonitorBrightness(h, out uint min, out _, out uint max))
                    SetMonitorBrightness(h, (uint)(min + (max - min) * percent / 100));
                return 0;
            });
        }
        catch { }
    }

    static int WithPhysical(Func<IntPtr, int> f)
    {
        IntPtr mon = Native.MonitorFromPoint(new Native.POINT(), Native.MONITOR_DEFAULTTOPRIMARY);
        if (!GetNumberOfPhysicalMonitorsFromHMONITOR(mon, out uint n) || n == 0) return -1;
        var arr = new PHYSICAL_MONITOR[n];
        if (!GetPhysicalMonitorsFromHMONITOR(mon, n, arr)) return -1;
        try { return f(arr[0].hPhysicalMonitor); }
        finally { DestroyPhysicalMonitors(n, arr); }
    }
}

// ======================= Wi-Fi / Bluetooth radios =======================
public static class Radios
{
    static async Task<Radio?> Find(RadioKind kind)
    {
        try
        {
            if (await Radio.RequestAccessAsync() != RadioAccessStatus.Allowed) return null;
            var all = await Radio.GetRadiosAsync();
            return all.FirstOrDefault(r => r.Kind == kind);
        }
        catch { return null; }
    }

    /// <summary>null = no such radio on this PC.</summary>
    public static async Task<bool?> IsOn(RadioKind kind)
    {
        var r = await Find(kind);
        return r == null ? null : r.State == RadioState.On;
    }

    public static async Task Set(RadioKind kind, bool on)
    {
        var r = await Find(kind);
        if (r != null) await r.SetStateAsync(on ? RadioState.On : RadioState.Off);
    }
}

// ======================= Network status =======================
public static class NetStatus
{
    public enum Kind { None, WiFi, Ethernet }

    public static (Kind kind, string name, int bars) Get()
    {
        try
        {
            var p = NetworkInformation.GetInternetConnectionProfile();
            if (p == null) return (Kind.None, "Not connected", 0);
            if (p.IsWlanConnectionProfile)
            {
                string ssid = p.WlanConnectionProfileDetails?.GetConnectedSsid() ?? p.ProfileName;
                int bars = p.GetSignalBars() ?? 3;
                return (Kind.WiFi, ssid, bars);
            }
            return (Kind.Ethernet, p.ProfileName ?? "Ethernet", 5);
        }
        catch { return (Kind.None, "Not connected", 0); }
    }
}

// ======================= Battery =======================
public static class Battery
{
    [StructLayout(LayoutKind.Sequential)]
    struct SYSTEM_POWER_STATUS { public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag; public int BatteryLifeTime, BatteryFullLifeTime; }
    [DllImport("kernel32.dll")] static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS s);

    /// <summary>percent -1 when there is no battery.</summary>
    public static (int percent, bool charging, bool saver) Get()
    {
        if (!GetSystemPowerStatus(out var s) || (s.BatteryFlag & 128) != 0 || s.BatteryLifePercent == 255) return (-1, false, false);
        return (s.BatteryLifePercent, s.ACLineStatus == 1, s.SystemStatusFlag == 1);
    }
}

// ======================= Now Playing =======================
public static class Media
{
    static GlobalSystemMediaTransportControlsSessionManager? _mgr;

    public static async Task<GlobalSystemMediaTransportControlsSession?> Session()
    {
        try
        {
            _mgr ??= await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            return _mgr.GetCurrentSession();
        }
        catch { return null; }
    }

    public sealed record Info(string Title, string Artist, bool Playing, System.Windows.Media.ImageSource? Art);

    public static async Task<Info?> GetInfo()
    {
        var s = await Session();
        if (s == null) return null;
        try
        {
            var p = await s.TryGetMediaPropertiesAsync();
            bool playing = s.GetPlaybackInfo().PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            System.Windows.Media.ImageSource? art = null;
            if (p.Thumbnail != null)
            {
                try
                {
                    using var ras = await p.Thumbnail.OpenReadAsync();
                    using var stream = ras.AsStreamForRead();
                    var ms = new System.IO.MemoryStream();
                    await stream.CopyToAsync(ms);
                    ms.Position = 0;
                    var bi = new System.Windows.Media.Imaging.BitmapImage();
                    bi.BeginInit(); bi.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad; bi.StreamSource = ms; bi.EndInit(); bi.Freeze();
                    art = bi;
                }
                catch { }
            }
            return new Info(p.Title ?? "", p.Artist ?? "", playing, art);
        }
        catch { return null; }
    }

    public static async Task PlayPause() { var s = await Session(); if (s != null) await s.TryTogglePlayPauseAsync(); }
    public static async Task Next() { var s = await Session(); if (s != null) await s.TrySkipNextAsync(); }
    public static async Task Previous() { var s = await Session(); if (s != null) await s.TrySkipPreviousAsync(); }
}

// ======================= Power / session =======================
public static class Power
{
    public static void Sleep() => Native.SetSuspendState(false, false, false);
    public static void Lock() => Native.LockWorkStation();
    public static void Restart() => Run("shutdown", "/r /t 0");
    public static void ShutDown() => Run("shutdown", "/s /t 0");
    public static void LogOut() => Native.ExitWindowsEx(0, 0);
    public static void DisplaySleep() => Native.PostMessage(Native.HWND_BROADCAST, Native.WM_SYSCOMMAND, new IntPtr(Native.SC_MONITORPOWER), new IntPtr(2));

    static void Run(string exe, string args)
    {
        try { Process.Start(new ProcessStartInfo(exe, args) { CreateNoWindow = true, UseShellExecute = false }); }
        catch (Exception ex) { Log.Error(exe, ex); }
    }
}

// ======================= System info (About This PC) =======================
public static class SysInfo
{
    public static string Cpu() =>
        (Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", "") as string ?? "").Trim();

    public static string Gpu()
    {
        try
        {
            using var s = new ManagementObjectSearcher("SELECT Name FROM Win32_VideoController");
            var names = new List<string>();
            foreach (ManagementObject o in s.Get()) if (o["Name"] is string n) names.Add(n);
            return string.Join(", ", names);
        }
        catch { return ""; }
    }

    public static string Memory()
    {
        var m = new Native.MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<Native.MEMORYSTATUSEX>() };
        return Native.GlobalMemoryStatusEx(ref m) ? $"{Math.Round(m.ullTotalPhys / 1024d / 1024 / 1024)} GB" : "";
    }

    public static string WindowsVersion()
    {
        const string k = @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion";
        string product = Microsoft.Win32.Registry.GetValue(k, "ProductName", "Windows") as string ?? "Windows";
        string display = Microsoft.Win32.Registry.GetValue(k, "DisplayVersion", "") as string ?? "";
        int build = Environment.OSVersion.Version.Build;
        if (build >= 22000) product = product.Replace("Windows 10", "Windows 11");
        return $"{product} {display} (build {build})".Trim();
    }

    public static string Storage()
    {
        try
        {
            var d = new System.IO.DriveInfo(System.IO.Path.GetPathRoot(Environment.SystemDirectory)!);
            return $"{d.AvailableFreeSpace / 1_000_000_000} GB available of {d.TotalSize / 1_000_000_000} GB";
        }
        catch { return ""; }
    }
}
