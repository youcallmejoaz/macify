using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Macify.Core;

/// <summary>High-resolution icons for files, exes, shortcuts and Store apps via the Windows shell (with alpha).</summary>
public static class IconLoader
{
    static readonly ConcurrentDictionary<string, ImageSource?> Cache = new(StringComparer.OrdinalIgnoreCase);

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItemImageFactory { [PreserveSig] int GetImage(Native.SIZE size, int flags, out IntPtr phbm); }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    static extern void SHCreateItemFromParsingName(string path, IntPtr pbc, [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory ppv);

    const int SIIGBF_BIGGERSIZEOK = 0x1, SIIGBF_ICONONLY = 0x4;

    /// <summary>parsingName: a file path, or "shell:AppsFolder\AUMID".</summary>
    public static ImageSource? Get(string parsingName, int size = 64, bool thumbnail = false)
    {
        if (string.IsNullOrWhiteSpace(parsingName)) return null;
        string key = parsingName + "|" + size + "|" + thumbnail;
        if (Cache.TryGetValue(key, out var hit)) return hit;
        ImageSource? img = null;
        try
        {
            SHCreateItemFromParsingName(parsingName, IntPtr.Zero, typeof(IShellItemImageFactory).GUID, out var factory);
            try
            {
                int flags = SIIGBF_BIGGERSIZEOK | (thumbnail ? 0 : SIIGBF_ICONONLY);
                if (factory.GetImage(new Native.SIZE { cx = size, cy = size }, flags, out IntPtr hbm) == 0 && hbm != IntPtr.Zero)
                {
                    try { img = FromHBitmap(hbm); }
                    finally { Native.DeleteObject(hbm); }
                }
            }
            finally { Marshal.ReleaseComObject(factory); }
        }
        catch { img = null; }
        Cache[key] = img;
        return img;
    }

    /// <summary>Copies a 32-bit DIB section keeping its alpha channel (CreateBitmapSourceFromHBitmap drops it).</summary>
    static unsafe BitmapSource? FromHBitmap(IntPtr hbm)
    {
        if (Native.GetObject(hbm, Marshal.SizeOf<Native.DIBSECTION>(), out var ds) == 0) return null;
        var bm = ds.dsBm;
        if (bm.bmBits == IntPtr.Zero || bm.bmBitsPixel != 32)
        {
            var bs = System.Windows.Interop.Imaging.CreateBitmapSourceFromHBitmap(hbm, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            bs.Freeze();
            return bs;
        }
        int w = bm.bmWidth, h = Math.Abs(bm.bmHeight), stride = bm.bmWidthBytes;
        var pixels = new byte[stride * h];
        bool bottomUp = ds.dsBmih.biHeight > 0 || bm.bmHeight > 0;
        byte* src = (byte*)bm.bmBits;
        bool anyAlpha = false;
        for (int y = 0; y < h; y++)
        {
            int srcRow = bottomUp ? h - 1 - y : y;
            Marshal.Copy((IntPtr)(src + srcRow * stride), pixels, y * stride, stride);
        }
        for (int i = 3; i < pixels.Length; i += 4) if (pixels[i] != 0) { anyAlpha = true; break; }
        if (!anyAlpha) for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
        var result = BitmapSource.Create(w, h, 96, 96, PixelFormats.Pbgra32, null, pixels, stride);
        result.Freeze();
        return result;
    }

    public static void Invalidate(string parsingName)
    {
        foreach (var k in Cache.Keys)
            if (k.StartsWith(parsingName + "|", StringComparison.OrdinalIgnoreCase)) Cache.TryRemove(k, out _);
    }

    public static ImageSource? ForApp(string? exePath, string? aumid, string? launch, int size = 128)
    {
        if (!string.IsNullOrEmpty(aumid)) { var a = Get(@"shell:AppsFolder\" + aumid, size); if (a != null) return a; }
        if (!string.IsNullOrEmpty(exePath) && !exePath.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase))
        { var e = Get(exePath, size); if (e != null) return e; }
        if (!string.IsNullOrEmpty(launch)) { var l = Get(launch, size); if (l != null) return l; }
        return !string.IsNullOrEmpty(exePath) ? Get(exePath, size) : null;
    }
}
