using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Macify.Core;

/// <summary>
/// Small pictures of app windows for the tablet app switcher. A minimised window has nothing to show live, so its
/// last look is kept from when you left it (switched away or went home). Tablet mode only; ~1 MB per app at most.
/// </summary>
public static class AppSnapshots
{
    const int MaxWidth = 720;
    static readonly Dictionary<IntPtr, BitmapSource> Cache = new();

    [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int w, int h);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);

    public static BitmapSource? Get(IntPtr h) => Cache.TryGetValue(h, out var b) ? b : null;

    public static void Forget(IntPtr h) => Cache.Remove(h);

    /// <summary>Take a picture of the window as it is now (works even if covered). Skips minimised windows.</summary>
    public static BitmapSource? Capture(IntPtr h)
    {
        if (h == IntPtr.Zero || Native.IsIconic(h) || !Native.IsWindowVisible(h)) return Get(h);
        if (!Native.GetWindowRect(h, out var r) || r.Width < 40 || r.Height < 40) return Get(h);
        IntPtr screen = GetDC(IntPtr.Zero), mem = IntPtr.Zero, bmp = IntPtr.Zero, old = IntPtr.Zero;
        try
        {
            mem = CreateCompatibleDC(screen);
            bmp = CreateCompatibleBitmap(screen, r.Width, r.Height);
            old = SelectObject(mem, bmp);
            if (!PrintWindow(h, mem, 2 /*PW_RENDERFULLCONTENT*/)) return Get(h);
            SelectObject(mem, old); old = IntPtr.Zero;
            BitmapSource src = Imaging.CreateBitmapSourceFromHBitmap(bmp, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            if (src.PixelWidth > MaxWidth)
            {
                double k = MaxWidth / (double)src.PixelWidth;
                src = new TransformedBitmap(src, new ScaleTransform(k, k));
            }
            var frozen = new WriteableBitmap(src); // detach from the GDI bitmap
            frozen.Freeze();
            Cache[h] = frozen;
            if (Cache.Count > 40) Prune();
            return frozen;
        }
        catch (Exception ex) { Log.Error("snapshot", ex); return Get(h); }
        finally
        {
            if (old != IntPtr.Zero) SelectObject(mem, old);
            if (bmp != IntPtr.Zero) DeleteObject(bmp);
            if (mem != IntPtr.Zero) DeleteDC(mem);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    static void Prune()
    {
        var dead = new List<IntPtr>();
        foreach (var k in Cache.Keys) if (!Native.IsWindow(k)) dead.Add(k);
        foreach (var k in dead) Cache.Remove(k);
    }

    public static void Clear() => Cache.Clear();
}
