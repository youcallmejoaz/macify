using System;
using System.Windows.Threading;

namespace Macify.Core;

/// <summary>Triggers an action when the pointer rests in a screen corner.</summary>
public sealed class HotCorners
{
    public static readonly string[] Actions =
        { "None", "MissionControl", "Launchpad", "ShowDesktop", "Spotlight", "NotificationCenter", "ControlCenter", "LockScreen", "ScreenSaver", "DisplaySleep" };

    public static string Label(string action) => action switch
    {
        "MissionControl" => "Mission Control",
        "ShowDesktop" => "Desktop",
        "NotificationCenter" => "Notification Centre",
        "ControlCenter" => "Control Centre",
        "LockScreen" => "Lock Screen",
        "ScreenSaver" => "Start Screen Saver",
        "DisplaySleep" => "Put Display to Sleep",
        "None" => "—",
        _ => action,
    };

    public event Action<string>? Triggered;
    readonly DispatcherTimer _timer;
    string? _corner;
    DateTime _enteredAt;
    bool _fired;

    public HotCorners()
    {
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Background, (_, _) => Tick(), Dispatcher.CurrentDispatcher);
    }

    /// <summary>Off in tablet mode: fingers on screen edges shouldn't fire corners.</summary>
    public bool Paused { get; set; }

    public void Update()
    {
        var s = Settings.Current;
        bool any = !Paused && s.CornerTopLeft != "None" || s.CornerTopRight != "None" || s.CornerBottomLeft != "None" || s.CornerBottomRight != "None";
        if (any) _timer.Start(); else _timer.Stop();
    }

    void Tick()
    {
        if (!Native.GetCursorPos(out var p)) return;
        var (b, _, scale) = Native.PrimaryMonitor();
        int tol = 2, leave = (int)(24 * scale);
        string? corner = null;
        if (p.X <= b.Left + tol && p.Y <= b.Top + tol) corner = "TL";
        else if (p.X >= b.Right - 1 - tol && p.Y <= b.Top + tol) corner = "TR";
        else if (p.X <= b.Left + tol && p.Y >= b.Bottom - 1 - tol) corner = "BL";
        else if (p.X >= b.Right - 1 - tol && p.Y >= b.Bottom - 1 - tol) corner = "BR";

        if (corner == null)
        {
            // re-arm only once the pointer has really left the corner area
            if (_corner != null)
            {
                bool far = (p.X > b.Left + leave && p.X < b.Right - leave) || (p.Y > b.Top + leave && p.Y < b.Bottom - leave);
                if (far) { _corner = null; _fired = false; }
            }
            return;
        }

        if (corner != _corner) { _corner = corner; _enteredAt = DateTime.Now; _fired = false; return; }
        if (_fired || (DateTime.Now - _enteredAt).TotalMilliseconds < Settings.Current.CornerDelayMs) return;
        if ((Native.GetAsyncKeyState(0x01) & 0x8000) != 0) return;               // dragging something
        if (WindowTracker.IsFullscreen(Native.GetForegroundWindow())) return;     // games / video
        _fired = true;
        var s = Settings.Current;
        string action = corner switch { "TL" => s.CornerTopLeft, "TR" => s.CornerTopRight, "BL" => s.CornerBottomLeft, _ => s.CornerBottomRight };
        if (action != "None") Triggered?.Invoke(action);
    }
}
