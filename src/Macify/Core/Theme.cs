using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace Macify.Core;

/// <summary>Colours, fonts and the light/dark switch. Brushes live in Application.Resources so DynamicResource updates live.</summary>
public static class Theme
{
    public static event Action? Changed;
    public static bool IsDark { get; private set; }
    public static bool HasSFPro { get; private set; }
    public static FontFamily Font { get; private set; } = new("Segoe UI");
    public static FontFamily Icons { get; } = new("Segoe Fluent Icons, Segoe MDL2 Assets");

    const string PersonalizeKey = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    public static void Init()
    {
        // Reading the registry is ~1000x cheaper than enumerating every installed font (Fonts.SystemFontFamilies).
        string? sf = FindSFPro();
        HasSFPro = sf != null;
        Font = new FontFamily(sf != null ? sf + ", Segoe UI Variable Text, Segoe UI" : "Segoe UI Variable Text, Segoe UI");
        Refresh();
        SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle)
                Application.Current?.Dispatcher.BeginInvoke(Refresh);
        };
    }

    static string? FindSFPro()
    {
        var names = new System.Collections.Generic.List<string>();
        foreach (var hive in new[] { Registry.LocalMachine, Registry.CurrentUser })
        {
            try
            {
                using var k = hive.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts");
                if (k != null) names.AddRange(k.GetValueNames());
            }
            catch { }
        }
        bool Has(string prefix) => names.Any(n => n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        if (Has("SF Pro Text")) return "SF Pro Text";
        if (Has("SF Pro Display")) return "SF Pro Display";
        if (Has("SF Pro")) return "SF Pro";
        return null;
    }

    public static bool ReadWindowsDark()
    {
        try { return Convert.ToInt32(Registry.GetValue(PersonalizeKey, "AppsUseLightTheme", 1) ?? 1) == 0; }
        catch { return false; }
    }

    /// <summary>Switch Windows itself (apps + system) to light or dark.</summary>
    public static void SetWindowsDark(bool dark)
    {
        if (ReadWindowsDark() == dark) return;
        int v = dark ? 0 : 1;
        Registry.SetValue(PersonalizeKey, "AppsUseLightTheme", v, RegistryValueKind.DWord);
        Registry.SetValue(PersonalizeKey, "SystemUsesLightTheme", v, RegistryValueKind.DWord);
        Native.SendMessageTimeout(Native.HWND_BROADCAST, Native.WM_SETTINGCHANGE, IntPtr.Zero, "ImmersiveColorSet", 2, 200, out _);
        Refresh();
    }

    public static void Refresh()
    {
        bool dark = ReadWindowsDark();
        bool changed = dark != IsDark || Application.Current.Resources["Fg"] == null;
        IsDark = dark;
        var r = Application.Current.Resources;
        r["MacFont"] = Font;
        r["IconFont"] = Icons;
        r["Fg"] = B(dark ? "#F5FFFFFF" : "#E6000000");
        r["FgDim"] = B(dark ? "#99FFFFFF" : "#8C000000");
        r["PanelTint"] = B(dark ? "#33000000" : "#40FFFFFF");
        r["PanelBorder"] = B(dark ? "#33FFFFFF" : "#26000000");
        r["TileBg"] = B(dark ? "#1FFFFFFF" : "#8CFFFFFF");
        r["TileBgHover"] = B(dark ? "#33FFFFFF" : "#CCFFFFFF");
        r["MenuBg"] = B(dark ? "#F02A2A2C" : "#F5F2F2F2");
        r["MenuHover"] = B(dark ? "#260A84FF" : "#260A84FF");
        r["Separator"] = B(dark ? "#26FFFFFF" : "#1F000000");
        r["Accent"] = B(dark ? "#FF0A84FF" : "#FF007AFF");
        r["AccentFg"] = B("#FFFFFFFF");
        r["HoverBg"] = B(dark ? "#26FFFFFF" : "#1A000000");
        r["BannerBg"] = B(dark ? "#F02C2C2E" : "#F5F6F6F8");
        r["PanelBg"] = B(dark ? "#F2252527" : "#F5F3F3F5");
        r["DockBg"] = B(dark ? "#D12A2A2D" : "#C7F7F7F9");
        r["DockBorder"] = B(dark ? "#40FFFFFF" : "#33FFFFFF");
        r["SettingsBg"] = B(dark ? "#FF1E1E1E" : "#FFF5F5F7");
        r["SettingsSidebar"] = B(dark ? "#FF2A2A2A" : "#FFE8E8EA");
        r["SettingsCard"] = B(dark ? "#FF2C2C2E" : "#FFFFFFFF");
        r["InputBg"] = B(dark ? "#FF3A3A3C" : "#FFFFFFFF");
        if (changed) Changed?.Invoke();
    }

    public static SolidColorBrush B(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }

    public static Brush Res(string key) => (Brush)Application.Current.Resources[key];

    // Acrylic tint colours in AABBGGRR for the accent policy.
    public static uint PanelGradient => IsDark ? 0xCC1E1E1Eu : 0xCCF2F2F2u;
    public static uint BarGradient => IsDark ? 0x99141414u : 0xA6F5F5F5u;
    public static uint DockGradient => IsDark ? 0x80303030u : 0x80F2F2F2u;
}

/// <summary>Blur-behind ("acrylic") and rounded clipping for Macify's own windows.</summary>
public static class Backdrop
{
    const int WCA_ACCENT_POLICY = 19;
    const int ACCENT_ENABLE_BLURBEHIND = 3, ACCENT_ENABLE_ACRYLICBLURBEHIND = 4;

    public static bool IsWin11 => Environment.OSVersion.Version.Build >= 22000;

    /// <summary>Attach blur + optional rounded clip. Call once; it keeps itself updated on resize and theme change.</summary>
    public static void Attach(Window w, Func<uint> gradient, double cornerRadius)
    {
        void Apply()
        {
            IntPtr h = new WindowInteropHelper(w).Handle;
            if (h == IntPtr.Zero) return;
            SetAccent(h, gradient());
            int dark = Theme.IsDark ? 1 : 0;
            Native.DwmSetWindowAttribute(h, Native.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, 4);
            if (IsWin11)
            {
                int none = 1; // DWMWCP_DONOTROUND: we clip ourselves so the blur matches the shape exactly
                Native.DwmSetWindowAttribute(h, Native.DWMWA_WINDOW_CORNER_PREFERENCE, ref none, 4);
            }
            UpdateRegion(w, cornerRadius);
        }
        if (new WindowInteropHelper(w).Handle != IntPtr.Zero) Apply();
        else w.SourceInitialized += (_, _) => Apply();
        w.SizeChanged += (_, _) => UpdateRegion(w, cornerRadius);
        Action onTheme = () => w.Dispatcher.BeginInvoke(Apply);
        Theme.Changed += onTheme;
        w.Closed += (_, _) => Theme.Changed -= onTheme;
    }

    /// <summary>Turn the blur off (or back on with <see cref="SetAccent"/>).</summary>
    public static void Disable(IntPtr hwnd) => SetAccent(hwnd, 0, 0);

    public static void SetAccent(IntPtr hwnd, uint gradient) => SetAccent(hwnd, gradient, ACCENT_ENABLE_ACRYLICBLURBEHIND);

    static void SetAccent(IntPtr hwnd, uint gradient, int state)
    {
        var accent = new Native.ACCENTPOLICY { AccentState = state, AccentFlags = state == 0 ? 0 : 2, GradientColor = gradient };
        int size = Marshal.SizeOf(accent);
        IntPtr ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(accent, ptr, false);
            var data = new Native.WINCOMPATTRDATA { Attribute = WCA_ACCENT_POLICY, Data = ptr, SizeOfData = size };
            Native.SetWindowCompositionAttribute(hwnd, ref data);
        }
        finally { Marshal.FreeHGlobal(ptr); }
    }

    public static void UpdateRegion(Window w, double radiusDip)
    {
        IntPtr h = new WindowInteropHelper(w).Handle;
        if (h == IntPtr.Zero || radiusDip <= 0) return;
        if (!Native.GetWindowRect(h, out var r)) return;
        double scale = VisualTreeHelper.GetDpi(w).DpiScaleX;
        int rad = (int)Math.Round(radiusDip * scale * 2);
        IntPtr rgn = Native.CreateRoundRectRgn(0, 0, r.Width + 1, r.Height + 1, rad, rad);
        Native.SetWindowRgn(h, rgn, true); // the system owns rgn now
    }
}

/// <summary>Helpers for Macify's chrome windows (no taskbar button, no Alt-Tab entry, optionally never takes focus).</summary>
public static class WinChrome
{
    public static void MakeShellWindow(Window w, bool noActivate)
    {
        w.WindowStyle = WindowStyle.None;
        w.ResizeMode = ResizeMode.NoResize;
        w.ShowInTaskbar = false;
        w.Topmost = true;
        if (noActivate) w.ShowActivated = false;
        w.SourceInitialized += (_, _) =>
        {
            IntPtr h = new WindowInteropHelper(w).Handle;
            Native.AddExStyle(h, Native.WS_EX_TOOLWINDOW | (noActivate ? Native.WS_EX_NOACTIVATE : 0));
        };
    }

    public static IntPtr Handle(Window w) => new WindowInteropHelper(w).EnsureHandle();

    public static void ToTop(Window w)
    {
        IntPtr h = new WindowInteropHelper(w).Handle;
        if (h != IntPtr.Zero)
            Native.SetWindowPos(h, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
    }
}
