using System.Windows;
using Macify.Core;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace Macify.UI;

/// <summary>A floating app icon that follows the finger across windows (above the Dock and the home screen).</summary>
sealed class DragGhost
{
    readonly Window _w;

    public DragGhost(ImageSource? icon, double size)
    {
        var img = new Image { Source = icon, Width = size, Height = size, Opacity = 0.95,
            Effect = new DropShadowEffect { BlurRadius = 16, ShadowDepth = 3, Opacity = 0.35 } };
        _w = new Window
        {
            WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent, ShowInTaskbar = false,
            Topmost = true, ShowActivated = false, Width = size + 20, Height = size + 20, Content = img, IsHitTestVisible = false,
        };
        _w.SourceInitialized += (_, _) => Native.AddExStyle(new WindowInteropHelper(_w).Handle, Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | 0x20 /*WS_EX_TRANSPARENT*/);
    }

    /// <summary>Centre the icon on a screen point (DIPs).</summary>
    public void MoveTo(Point screen)
    {
        _w.Left = screen.X - _w.Width / 2; _w.Top = screen.Y - _w.Height / 2;
        if (!_w.IsVisible) _w.Show();
    }

    public void Close() { try { _w.Close(); } catch { } }
}
