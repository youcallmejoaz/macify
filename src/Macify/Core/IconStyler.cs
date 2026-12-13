using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace Macify.Core;

/// <summary>
/// Gives every app icon the macOS shape: a squircle tile with the standard margin and a soft shadow.
/// Icons that already fill their square are clipped to the squircle; free-form icons sit centred on a light plate
/// (what macOS itself does with icons that don't follow the shape). Rendered once per icon and size, then cached.
/// </summary>
public static class IconStyler
{
    const double Body = 0.84;     // tile size relative to the canvas (macOS: 824/1024 ≈ 0.80; a touch larger reads better on Windows)
    static readonly ConditionalWeakTable<ImageSource, Dictionary<int, ImageSource>> Cache = new();

    public static ImageSource? Style(ImageSource? src, int px)
    {
        if (src is not BitmapSource bmp) return src;
        var bySize = Cache.GetOrCreateValue(src);
        lock (bySize)
        {
            if (bySize.TryGetValue(px, out var done)) return done;
            ImageSource result;
            try { result = Render(bmp, px); }
            catch (Exception ex) { Log.Error("icon style", ex); result = src; }
            bySize[px] = result;
            return result;
        }
    }

    /// <summary>A continuous-corner "squircle" (superellipse, n = 5) inside the given rectangle.</summary>
    public static Geometry Squircle(Rect r)
    {
        const int steps = 120;
        const double n = 5;
        double a = r.Width / 2, b = r.Height / 2, cx = r.X + a, cy = r.Y + b;
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            for (int i = 0; i <= steps; i++)
            {
                double t = 2 * Math.PI * i / steps, c = Math.Cos(t), s = Math.Sin(t);
                var p = new Point(cx + a * Math.Sign(c) * Math.Pow(Math.Abs(c), 2 / n), cy + b * Math.Sign(s) * Math.Pow(Math.Abs(s), 2 / n));
                if (i == 0) ctx.BeginFigure(p, true, true); else ctx.LineTo(p, true, true);
            }
        }
        g.Freeze();
        return g;
    }

    static ImageSource Render(BitmapSource src, int px)
    {
        // --- look at the pixels: where is the artwork, and does it already fill its square?
        var bgra = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
        int w = bgra.PixelWidth, h = bgra.PixelHeight;
        var pixels = new byte[w * h * 4];
        bgra.CopyPixels(pixels, w * 4, 0);
        int minX = w, minY = h, maxX = -1, maxY = -1;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                if (pixels[(y * w + x) * 4 + 3] > 24)
                {
                    if (x < minX) minX = x; if (x > maxX) maxX = x;
                    if (y < minY) minY = y; if (y > maxY) maxY = y;
                }
        if (maxX < 0) return src; // fully transparent: leave alone
        int bw = maxX - minX + 1, bh = maxY - minY + 1;
        long solid = 0;
        for (int y = minY; y <= maxY; y++)
            for (int x = minX; x <= maxX; x++)
                if (pixels[(y * w + x) * 4 + 3] > 200) solid++;
        double fill = solid / (double)(bw * bh);
        bool squareish = Math.Abs(bw - bh) <= Math.Max(bw, bh) * 0.08;
        bool plate = squareish && fill > 0.86 && bw > w * 0.6;
        var art = new CroppedBitmap(bgra, new Int32Rect(minX, minY, bw, bh));

        // --- draw: shadow, tile, artwork
        double body = px * Body, o = (px - body) / 2, top = o - px * 0.012;
        var tileRect = new Rect(o, top, body, body);
        var shape = Squircle(tileRect);

        var shadow = new DrawingVisual { Effect = new BlurEffect { Radius = px * 0.035, RenderingBias = RenderingBias.Quality } };
        using (var dc = shadow.RenderOpen())
        {
            dc.PushTransform(new TranslateTransform(0, px * 0.018));
            dc.DrawGeometry(new SolidColorBrush(Color.FromArgb(0x55, 0, 0, 0)), null, shape);
            dc.Pop();
        }

        var main = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(main, BitmapScalingMode.HighQuality);
        using (var dc = main.RenderOpen())
        {
            if (plate)
            {
                dc.PushClip(shape);
                dc.DrawImage(art, tileRect);
                dc.Pop();
            }
            else
            {
                var plateBrush = new LinearGradientBrush(Color.FromRgb(0xFF, 0xFF, 0xFF), Color.FromRgb(0xE9, 0xE9, 0xEE), 90);
                dc.DrawGeometry(plateBrush, null, shape);
                double inner = body * 0.70;
                double scale = inner / Math.Max(bw, bh);
                double aw = bw * scale, ah = bh * scale;
                dc.DrawImage(art, new Rect(o + (body - aw) / 2, top + (body - ah) / 2, aw, ah));
            }
            // hairline edge + a faint top highlight, like macOS tiles
            dc.DrawGeometry(null, new Pen(new SolidColorBrush(Color.FromArgb(0x1F, 0, 0, 0)), Math.Max(1, px / 128.0)), shape);
            var gloss = new LinearGradientBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 90);
            dc.PushClip(shape);
            dc.DrawRectangle(gloss, null, new Rect(o, top, body, body * 0.5));
            dc.Pop();
        }

        var rtb = new RenderTargetBitmap(px, px, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(shadow);
        rtb.Render(main);
        rtb.Freeze();
        return rtb;
    }
}
