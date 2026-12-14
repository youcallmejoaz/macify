using System;
using System.Linq;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Macify.Core;
using Macify.UI;

namespace Macify;

/// <summary>Owns every Macify module and turns them on/off from Settings.</summary>
public sealed class Shell
{
    public static Shell? Current { get; private set; }

    DockBar? _dock;
    MenuBar? _menuBar;
    ControlCenterWindow? _cc;
    NotificationCenterWindow? _nc;
    SpotlightWindow? _spotlight;
    public NotificationService Notifications { get; } = new();
    readonly KeyboardHook _keys = new();
    readonly HotCorners _corners = new();
    readonly TouchpadGestures _gestures = new();
    readonly DispatcherTimer _watch;
    HwndSource? _hotkeyWindow, _broadcastWindow;
    uint _taskbarCreatedMsg;
    DispatcherTimer? _recoverTimer;
    bool _spotlightHotkeyRegistered;
    Native.WinEventProc? _winEventProc;
    IntPtr _winEventHook, _winEventHook2, _winEventHook3, _winEventHook4;
    string _personalizeSignature = "";
    bool _fullscreen;
    bool _quitting;
    // iPad layout (360° convertible folded into tablet)
    bool _tablet;
    IPadHomeWindow? _home;
    HomeIndicator? _indicator;
    DispatcherTimer? _tabletDebounce;

    const int HotkeySpotlight = 0xB001;

    public Shell()
    {
        Current = this;
        // slow fallback only: the foreground hook does the real work
        _watch = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.ApplicationIdle, (_, _) => CheckFullscreen(), Dispatcher.CurrentDispatcher);
    }

    public async void Start()
    {
        Theme.Init();
        await System.Threading.Tasks.Task.Yield();

        // message-only window for RegisterHotKey
        _hotkeyWindow = new HwndSource(new HwndSourceParameters("MacifyHotkeys") { ParentWindow = new IntPtr(-3), Width = 0, Height = 0 });
        _hotkeyWindow.AddHook(HotkeyProc);
        // hidden top-level window: message-only windows don't get broadcasts like "TaskbarCreated" (Explorer restarted)
        _taskbarCreatedMsg = Native.RegisterWindowMessage("TaskbarCreated");
        _broadcastWindow = new HwndSource(new HwndSourceParameters("MacifyBroadcast") { WindowStyle = unchecked((int)0x80000000), ExtendedWindowStyle = 0x80, Width = 0, Height = 0 });
        _broadcastWindow.AddHook(BroadcastProc);
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;

        _keys.Command += cmd => Application.Current.Dispatcher.BeginInvoke(() => OnKeyCommand(cmd));
        _keys.Start();
        _corners.Triggered += RunAction;
        _gestures.Gesture += RunGesture;

        _winEventProc = OnWinEvent;
        const uint flags = Native.WINEVENT_OUTOFCONTEXT | Native.WINEVENT_SKIPOWNPROCESS;
        _winEventHook = Native.SetWinEventHook(Native.EVENT_SYSTEM_FOREGROUND, Native.EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, _winEventProc, 0, 0, flags);
        _winEventHook2 = Native.SetWinEventHook(Native.EVENT_SYSTEM_MINIMIZESTART, Native.EVENT_SYSTEM_MINIMIZEEND, IntPtr.Zero, _winEventProc, 0, 0, flags);
        _winEventHook3 = Native.SetWinEventHook(Native.EVENT_OBJECT_DESTROY, Native.EVENT_OBJECT_HIDE, IntPtr.Zero, _winEventProc, 0, 0, flags);
        // Start and Task View are never created or shown, only uncloaked: catch them the moment they appear
        _winEventHook4 = Native.SetWinEventHook(0x8018 /*EVENT_OBJECT_UNCLOAKED*/, 0x8018, IntPtr.Zero, _winEventProc, 0, 0, flags);
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplayChanged;

        // the app catalog (names/icons for Store apps, Launchpad, Spotlight) is heavy: load it once things are idle
        var late = new DispatcherTimer(DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromSeconds(8) };
        late.Tick += (_, _) => { late.Stop(); _ = AppCatalog.RefreshAsync(); };
        late.Start();

        Settings.Changed += Apply;
        Apply();
        Personalize.Start(); // also runs the wallpaper guard
        _watch.Start();
        OnForeground(Native.GetForegroundWindow());
        Log.Info($"Macify started in {(DateTime.Now - System.Diagnostics.Process.GetCurrentProcess().StartTime).TotalMilliseconds:0} ms");
    }

    // ------------------------------------------------------------------ apply settings
    void Apply()
    {
        if (_quitting) return;
        var s = Settings.Current;
        try
        {
            Personalize.SetStartAtLogin(s.StartAtLogin);

            // menu bar first so the Dock's work-area maths sees it
            if (s.MenuBarEnabled)
            {
                if (_menuBar == null) { _menuBar = new MenuBar(this); _menuBar.Show(); }
                else if (!_menuBar.IsVisible) _menuBar.Show();
                else _menuBar.Reload();
            }
            else _menuBar?.Hide();

            if (s.DockEnabled)
            {
                if (_dock == null) { _dock = new DockBar(); _dock.Show(); }
                else if (!_dock.IsVisible) _dock.Show();
                else _dock.Reload();
            }
            else _dock?.Hide();

            if (s.HideTaskbar) Taskbar.Hide(); else Taskbar.Restore();

            _keys.MacShortcuts = s.MacShortcuts;
            _keys.MissionControlHotkey = s.MissionControlHotkey;
            _keys.WinKeyAction = s.WinKeyAction;
            UpdateSpotlightHotkey();

            if (s.MacNotifications) { if (!Notifications.Running) _ = Notifications.Start(); }
            else if (Notifications.Running || s.BannerBackup.Count > 0) Notifications.Stop();

            _corners.Update();

            if (s.MacGestures && _broadcastWindow != null) _gestures.Start(_broadcastWindow);
            else _gestures.Stop();

            string sig = $"{s.CustomCursors}|{s.CursorFolder}|{s.CustomSounds}|{s.SoundFolder}|{s.DynamicWallpaper}|{s.WallpaperFolder}|{s.Appearance}|{s.LightTime}|{s.DarkTime}";
            if (sig != _personalizeSignature) { _personalizeSignature = sig; Personalize.Apply(); }

            if (s.QuickLook) QuickLook.EnsureRunning();

            EvaluateTablet();
        }
        catch (Exception ex) { Log.Error("apply settings", ex); }
    }

    void UpdateSpotlightHotkey()
    {
        var s = Settings.Current;
        bool want = s.SpotlightEnabled && !s.MacShortcuts; // with Mac shortcuts on, the keyboard hook handles Alt+Space
        if (want == _spotlightHotkeyRegistered || _hotkeyWindow == null) return;
        if (want) _spotlightHotkeyRegistered = Native.RegisterHotKey(_hotkeyWindow.Handle, HotkeySpotlight, 0x0001 /*MOD_ALT*/ | 0x4000 /*NOREPEAT*/, 0x20);
        else { Native.UnregisterHotKey(_hotkeyWindow.Handle, HotkeySpotlight); _spotlightHotkeyRegistered = false; }
    }

    IntPtr HotkeyProc(IntPtr hwnd, int msg, IntPtr w, IntPtr l, ref bool handled)
    {
        if (msg == Native.WM_HOTKEY && w.ToInt32() == HotkeySpotlight) { ToggleSpotlight(); handled = true; }
        return IntPtr.Zero;
    }

    // ------------------------------------------------------------------ foreground & full screen
    void OnWinEvent(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (_quitting) return;
        if (ev == Native.EVENT_SYSTEM_FOREGROUND) { OnForeground(hwnd); return; }
        if (ev == 0x8018) { if (_tablet && idObject == 0) CatchWindowsShell(hwnd); return; }
        if (ev == Native.EVENT_SYSTEM_MINIMIZESTART || ev == Native.EVENT_SYSTEM_MINIMIZEEND) { _dock?.RequestRefresh(); return; }
        // show/hide/destroy fire for every object in the system: keep only real top-level windows
        if (idObject != 0 || idChild != 0 || hwnd == IntPtr.Zero) return;
        if (ev != Native.EVENT_OBJECT_DESTROY && Native.GetAncestor(hwnd, 2 /*GA_ROOT*/) != hwnd) return;
        if (ev == Native.EVENT_OBJECT_SHOW && Settings.Current.HideTaskbar && Native.GetClass(hwnd) == "Shell_TrayWnd") Taskbar.Enforce();
        if (ev == Native.EVENT_OBJECT_SHOW && _tablet) TabletMode.MaximizeIfApp(hwnd);
        _dock?.RequestRefresh();
    }

    IntPtr BroadcastProc(IntPtr hwnd, int msg, IntPtr w, IntPtr l, ref bool handled)
    {
        if (_taskbarCreatedMsg != 0 && (uint)msg == _taskbarCreatedMsg) ScheduleRecover("Explorer restarted");
        else if (msg == 0x001A /*WM_SETTINGCHANGE*/ && TabletMode.IsSlateChangeMessage(l))
        {
            // the hinge reports a few changes while it moves: act once it settles
            _tabletDebounce ??= new DispatcherTimer(TimeSpan.FromMilliseconds(400), DispatcherPriority.Background, (_, _) => { _tabletDebounce!.Stop(); EvaluateTablet(); }, Dispatcher.CurrentDispatcher);
            _tabletDebounce.Stop(); _tabletDebounce.Start();
        }
        return IntPtr.Zero;
    }

    void OnPowerModeChanged(object? sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode == Microsoft.Win32.PowerModes.Resume) Application.Current?.Dispatcher.BeginInvoke(() => ScheduleRecover("resumed"));
    }

    /// <summary>After Explorer restarts or the PC wakes: hide the taskbar again, re-reserve screen space,
    /// get back on top and make sure the wallpaper is still there. Runs once things settle.</summary>
    void ScheduleRecover(string why)
    {
        if (_quitting) return;
        _recoverTimer ??= new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
        _recoverTimer.Stop();
        _recoverTimer.Tick -= RecoverTick;
        _recoverTimer.Tick += RecoverTick;
        _recoverTimer.Start();
        Log.Info("recovering: " + why);
    }

    void RecoverTick(object? sender, EventArgs e)
    {
        _recoverTimer!.Stop();
        try
        {
            Native.InvalidateMonitors();
            if (Settings.Current.HideTaskbar) Taskbar.OnExplorerRestarted();
            _menuBar?.Reattach();
            _dock?.Reattach();
            WallpaperGuard.Check();
        }
        catch (Exception ex) { Log.Error("recover", ex); }
    }

    void OnDisplayChanged(object? sender, EventArgs e) => Application.Current?.Dispatcher.BeginInvoke(() =>
    {
        Native.InvalidateMonitors();
        _menuBar?.Reload();
        _dock?.Reload();
        if (_tablet)
        {
            // rotated (portrait ⇄ landscape): rebuild the home grid for the new shape
            _home?.CloseHome();
            _home = IPadHomeWindow.Create();
            if (_indicator?.IsVisible == true) _indicator.Show();
        }
    }, DispatcherPriority.Background);

    void OnForeground(IntPtr hwnd)
    {
        WindowTracker.NoteForeground(hwnd);
        _menuBar?.OnForegroundChanged();
        if (_tablet && Settings.Current.DebugPager) { Native.GetWindowThreadProcessId(hwnd, out uint dp); Log.Info($"fg event: {Native.GetClass(hwnd)} / {Native.GetProcessPath(dp)}"); }
        if (_tablet && CatchWindowsShell(hwnd)) return;
        if (_tablet && DesktopInFront(hwnd)) return;
        if (_tablet) TabletForeground(hwnd);
        CheckFullscreen();
        _dock?.RequestRefresh();
    }

    /// <summary>The Windows Start menu (it comes up when Windows takes a swipe from the bottom edge).</summary>
    static bool IsWindowsStart(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || Native.GetClass(hwnd) != "Windows.UI.Core.CoreWindow") return false;
        Native.GetWindowThreadProcessId(hwnd, out uint pid);
        var exe = Native.GetProcessPath(pid) ?? "";
        // older Windows 11 hosts Start in StartMenuExperienceHost; newer builds in SearchHost (Start and Search share it)
        return exe.EndsWith("StartMenuExperienceHost.exe", StringComparison.OrdinalIgnoreCase) || exe.EndsWith("SearchHost.exe", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Windows Task View (three-finger swipe up, Win+Tab): the full-screen XAML host, or the Windows 10 frame.</summary>
    static bool IsTaskView(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        string cls = Native.GetClass(hwnd);
        if (cls == "MultitaskingViewFrame") return true;
        if (cls != "XamlExplorerHostIslandWindow" || (Native.GetAsyncKeyState(0x12 /*Alt*/) & 0x8000) != 0) return false; // Alt+Tab uses the same host
        if (!Native.GetWindowRect(hwnd, out var r)) return false;
        var m = Native.MonitorBoundsFor(hwnd);
        return r.Left <= m.Left && r.Top <= m.Top && r.Right >= m.Right && r.Bottom >= m.Bottom;
    }

    long _caughtAt;

    /// <summary>Tablet: the Windows desktop took the focus (after "Show desktop", or the last app went away):
    /// the home screen is what belongs there, so put it back in front of the desktop.</summary>
    bool DesktopInFront(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || _home == null || Native.GetClass(hwnd) is not ("Progman" or "WorkerW")) return false;
        _home.Resurface();
        _dock?.EnsureOnHome();
        _indicator?.Hide();
        return false; // let the rest of the foreground handling run too
    }

    /// <summary>Tablet mode keeps Windows' own shell out of sight: Start (bottom-edge swipe) becomes "go home",
    /// Task View (three-finger swipe up) becomes Macify's app switcher. Returns true when it caught one.
    /// (Choosing "Start" for the Windows key in Settings keeps Start.)</summary>
    bool CatchWindowsShell(IntPtr hwnd)
    {
        if (!_tablet || Native.IsCloaked(hwnd) || !Native.IsWindowVisible(hwnd)) return false;
        bool start = IsWindowsStart(hwnd) && Settings.Current.WinKeyAction != "Start";
        bool taskView = !start && IsTaskView(hwnd);
        if (!start && !taskView) return false;
        if (Environment.TickCount64 - _caughtAt < 600) return true; // same one, already handled
        _caughtAt = Environment.TickCount64;
        Log.Info(start ? "tablet: Start menu came up, closing it and going home" : "tablet: Task View came up, showing the app switcher");
        if (Native.GetForegroundWindow() != hwnd) WindowTracker.Activate(hwnd);
        Native.Send(Native.Key(0x1B, false), Native.Key(0x1B, true)); // Esc closes either at once
        // if it's still there (it didn't take the key), toggle it shut with the Windows key / Win+Tab
        var check = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        check.Tick += (_, _) =>
        {
            check.Stop();
            if (Native.IsCloaked(hwnd) || !Native.IsWindowVisible(hwnd)) return;
            Log.Info("tablet: Esc didn't close it, toggling");
            if (start) Native.Send(Native.Key(0x5B, false), Native.Key(0x5B, true));
            else Native.Send(Native.Key(0x5B, false), Native.Key(0x09, false), Native.Key(0x09, true), Native.Key(0x5B, true));
        };
        check.Start();
        Application.Current.Dispatcher.BeginInvoke(() =>
        {
            if (start) { TabletSwitcher.Current?.CloseQuietly(); GoHome(); }
            else if (TabletSwitcher.Current == null) TabletSwitcher.Toggle(this);
        }, DispatcherPriority.Background);
        return true;
    }

    public void OnFullscreenHint(bool fullscreen) => CheckFullscreen();

    void CheckFullscreen()
    {
        var fgw = Native.GetForegroundWindow();
        // tablet: only a real app going full screen hides the bars (not Start, Task View or other shell overlays)
        bool fs = WindowTracker.IsFullscreen(fgw) && (!_tablet || IsTabletApp(fgw));
        if (fs == _fullscreen) return;
        _fullscreen = fs;
        _dock?.SetSuppressed(fs);
        _menuBar?.SetSuppressed(fs);
    }

    // ------------------------------------------------------------------ commands
    void OnKeyCommand(string cmd)
    {
        switch (cmd)
        {
            case "Spotlight": if (Settings.Current.SpotlightEnabled) ToggleSpotlight(); break;
            case "MissionControl": ShowMissionControl(); break;
            case "Launchpad": ToggleLaunchpad(); break;
            case "AppExpose": ShowAppExpose(); break;
            case "Minimize":
                var fg = Native.GetForegroundWindow();
                if (WindowTracker.IsAppWindow(fg)) WindowTracker.Minimize(fg);
                break;
            case "NextWindowOfApp": NextWindowOfApp(); break;
            case "AppSettings": Native.Chord(0x11, 0xBC); break;
        }
    }

    static void NextWindowOfApp()
    {
        var cur = WindowTracker.Describe(Native.GetForegroundWindow());
        if (cur == null) return;
        var same = WindowTracker.GetAppWindows().Where(w => w.GroupKey == cur.GroupKey && !w.Minimized).ToList();
        if (same.Count > 1) WindowTracker.Activate(same[^1].Hwnd); // bottom-most of the app's windows comes to the front
    }

    void RunAction(string action)
    {
        switch (action)
        {
            case "MissionControl": ShowMissionControl(); break;
            case "Launchpad": ToggleLaunchpad(); break;
            case "ShowDesktop": Native.Chord(0x5B, 0x44); break; // Win+D
            case "Spotlight": ToggleSpotlight(); break;
            case "NotificationCenter": ToggleNotificationCenter(); break;
            case "ControlCenter": ToggleControlCenter(); break;
            case "LockScreen": Power.Lock(); break;
            case "ScreenSaver":
                if (_hotkeyWindow != null) Native.PostMessage(_hotkeyWindow.Handle, Native.WM_SYSCOMMAND, new IntPtr(Native.SC_SCREENSAVE), IntPtr.Zero);
                break;
            case "DisplaySleep": Power.DisplaySleep(); break;
        }
    }

    /// <summary>Something launched an app (Launchpad, Spotlight): bounce its Dock icon like macOS.</summary>
    public void NotifyLaunch(CatalogApp app) => _dock?.BounceFor(app.Launch, app.ExePath, app.IsStore ? app.Id : null);

    void RunGesture(string g)
    {
        switch (g)
        {
            case "MissionControl": ShowMissionControl(); break;
            case "AppExpose": ShowAppExpose(); break;
            case "DesktopRight": _mc?.CloseAnimated(); Native.Chord(0x11, 0x5B, 0x27); break; // Ctrl+Win+→
            case "DesktopLeft": _mc?.CloseAnimated(); Native.Chord(0x11, 0x5B, 0x25); break;  // Ctrl+Win+←
            case "Launchpad": _mc?.CloseAnimated(); ToggleLaunchpad(); break;
            case "ShowDesktop" when _tablet: GoHome(); break;
            case "ShowDesktop":
                if (LaunchpadWindow.Current != null) LaunchpadWindow.Current.Dismiss(); // spread closes Launchpad, like macOS
                else Native.Chord(0x5B, 0x44); // Win+D
                break;
        }
    }

    // ------------------------------------------------------------------ iPad layout
    void EvaluateTablet()
    {
        if (_quitting) return;
        bool want = TabletMode.Wanted;
        if (want == _tablet) return;
        _tablet = want;
        Log.Info(want ? "tablet layout on" : "tablet layout off");
        try
        {
            _corners.Paused = want;
            _corners.Update();
            PanelWindow.Touch = want;
            _menuBar?.SetTablet(want);
            _dock?.SetTablet(want);
            if (want)
            {
                LaunchpadWindow.Current?.Dismiss();
                Taskbar.SetWindowsTouchGestures(false);
                _home ??= IPadHomeWindow.Create();
                _indicator ??= new HomeIndicator(this);
                Application.Current.Dispatcher.BeginInvoke(TabletSwitcher.Prewarm, DispatcherPriority.ApplicationIdle);
                var fg = Native.GetForegroundWindow();
                TabletMode.MaximizeIfApp(fg);
                TabletForeground(fg);
                // some apps (Windows Terminal, Store apps) come forward before they're visible, so the event alone
                // can miss them: re-check the front window twice a second
                _tabletWatch ??= new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, _) => TabletWatch(), Application.Current.Dispatcher);
                _tabletWatch.Start();
            }
            else
            {
                _tabletWatch?.Stop();
                Taskbar.SetWindowsTouchGestures(true);
                _indicator?.Close(); _indicator = null;
                _home?.CloseHome(); _home = null;
                TabletSwitcher.Current?.CloseQuietly();
                AppSnapshots.Clear();
            }
        }
        catch (Exception ex) { Log.Error("tablet layout", ex); }
    }

    /// <summary>iPad: apps open full screen, and the home bar shows only over an app.</summary>
    IntPtr _tabletLastApp;

    DispatcherTimer? _tabletWatch;
    IntPtr _watchFg;

    IntPtr _seenFg;
    void TabletWatch()
    {
        if (_indicator == null || TabletSwitcher.Current != null) return;
        // self-healing: whatever Windows did (show desktop, three-finger swipes, a shell flyout), the home screen comes
        // back over the desktop and the Dock is there on it
        CheckFullscreen();
        _dock?.EnsureOnHome();
        var fg = Native.GetForegroundWindow();
        if (fg != _seenFg)
        {
            _seenFg = fg;
            if (Settings.Current.DebugPager) { Native.GetWindowThreadProcessId(fg, out uint pid); Log.Info($"fg: {Native.GetClass(fg)} / {Native.GetProcessPath(pid)}"); }
            if (CatchWindowsShell(fg)) return;
            if (DesktopInFront(fg)) return;
        }
        bool app = IsTabletApp(fg);
        if (app == _indicator.IsVisible && fg == _watchFg) return;
        if ((DateTime.Now - _homeAt).TotalMilliseconds < 1200) return; // windows are still on their way down
        _watchFg = fg;
        TabletForeground(fg);
    }

    static bool IsTabletApp(IntPtr h) => WindowTracker.IsAppWindow(h) && !WindowTracker.IsOwn(h) && !Native.IsIconic(h);

    void TabletForeground(IntPtr hwnd)
    {
        if (_indicator == null) return;
        // keep a picture of the app being left, for the app switcher
        if (_tabletLastApp != IntPtr.Zero && _tabletLastApp != hwnd)
        {
            var leaving = _tabletLastApp;
            Application.Current.Dispatcher.BeginInvoke(() => AppSnapshots.Capture(leaving), DispatcherPriority.Background);
        }
        if (IsTabletApp(hwnd))
        {
            _tabletLastApp = hwnd;
            if ((DateTime.Now - _homeAt).TotalMilliseconds > 1200) TabletMode.MaximizeIfApp(hwnd); // not while windows are on their way down
            _indicator.Show();
        }
        else if (!WindowTracker.IsOwn(hwnd)) _indicator.Hide(); // desktop / home screen
    }

    /// <summary>Swipe up from the home bar: back to the home screen. Minimises apps rather than Win+D,
    /// which would hide the home screen too.</summary>
    DateTime _homeAt;

    public void GoHome()
    {
        _homeAt = DateTime.Now;
        _cc?.HidePanel(); _nc?.HidePanel();
        if (_mc != null) _mc.CloseAnimated();
        foreach (var w in WindowTracker.GetAppWindows())
            if (!w.Minimized) { AppSnapshots.Capture(w.Hwnd); Native.ShowWindowAsync(w.Hwnd, 6 /*SW_MINIMIZE*/); }
        _tabletLastApp = IntPtr.Zero;
        _indicator?.Hide();
        _home?.Reset();
        _dock?.Peek();
    }

    /// <summary>Short swipe up from the home bar: show the Dock over the app.</summary>
    public void PeekDock() => _dock?.Peek();

    public void ToggleLaunchpad()
    {
        if (_mc != null) return;
        _cc?.HidePanel(); _nc?.HidePanel();
        if (_tablet) { TabletSwitcher.Current?.CloseQuietly(); GoHome(); return; } // tablet: the home screen is Launchpad
        LaunchpadWindow.Toggle();
    }

    public void ReloadDock() => _dock?.Reload();
    public bool DockContains(Point screen) => _dock?.Contains(screen) == true;
    public void PinToDock(DockItem item, double screenX) => _dock?.PinAt(item, screenX);
    public void PlaceOnHome(DockItem item, Point screen) => _home?.PlaceApp(item, screen);

    public void ToggleSpotlight() { _spotlight ??= new SpotlightWindow(); _spotlight.Toggle(); }
    public void ToggleControlCenter() { _cc ??= new ControlCenterWindow(this); _cc.Toggle(); }
    public void ToggleNotificationCenter() { _nc ??= new NotificationCenterWindow(Notifications); _nc.Toggle(); }

    MissionControlWindow? _mc;
    public void ShowMissionControl() => OpenMissionControl(null);

    /// <summary>App Exposé: Mission Control for just the front app's windows.</summary>
    public void ShowAppExpose()
    {
        var front = WindowTracker.Describe(WindowTracker.LastExternalForeground);
        OpenMissionControl(front?.GroupKey ?? "");
    }

    void OpenMissionControl(string? onlyApp)
    {
        if (_tablet && onlyApp == null) { _cc?.HidePanel(); _nc?.HidePanel(); TabletSwitcher.Toggle(this); return; } // iPad app switcher
        if (_mc != null) { _mc.CloseAnimated(); return; } // same gesture again closes it
        if (LaunchpadWindow.Current != null) LaunchpadWindow.Current.Dismiss();
        _cc?.HidePanel(); _nc?.HidePanel();
        _mc = new MissionControlWindow { SwipeToClose = _tablet };
        _mc.Closed += (_, _) => _mc = null;
        _mc.ShowAll(onlyApp);
    }

    public void OpenSettings() => SettingsWindow.Open(this);

    // ------------------------------------------------------------------ shutdown
    /// <summary>Undo everything Macify changed in Windows.</summary>
    public void RestoreSystem()
    {
        try { Taskbar.Restore(); } catch (Exception ex) { Log.Error("restore taskbar", ex); }
        try { Taskbar.SetWindowsTouchGestures(true); } catch { }
        try { Notifications.Stop(); } catch (Exception ex) { Log.Error("restore banners", ex); }
        try { Personalize.RestoreAll(); } catch (Exception ex) { Log.Error("restore personalize", ex); }
        try { if (_spotlightHotkeyRegistered && _hotkeyWindow != null) Native.UnregisterHotKey(_hotkeyWindow.Handle, HotkeySpotlight); } catch { }
    }

    /// <summary>Called from a crash handler; must not throw.</summary>
    public void EmergencyRestore()
    {
        try { Taskbar.Restore(); } catch { }
        try { Taskbar.SetWindowsTouchGestures(true); } catch { }
        try { NotificationService.RestoreWindowsBanners(); } catch { }
    }

    public void Quit()
    {
        if (_quitting) return;
        _quitting = true;
        _watch.Stop();
        _keys.Dispose();
        foreach (var h in new[] { _winEventHook, _winEventHook2, _winEventHook3, _winEventHook4 }) if (h != IntPtr.Zero) Native.UnhookWinEvent(h);
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
        Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        try { _broadcastWindow?.Dispose(); } catch { }
        RestoreSystem();
        try { _gestures.Stop(); } catch { } // gives Windows its own trackpad gestures back
        try { _indicator?.Close(); _home?.CloseHome(); } catch { }
        try { _dock?.Close(); } catch { }
        try { _menuBar?.Close(); } catch { }
        Log.Info("Macify quit");
        Application.Current.Shutdown();
    }

    public void RestoreDefaults()
    {
        Settings.Current.StartAtLogin = false;
        Personalize.SetStartAtLogin(false);
        Settings.Save();
        Quit();
    }
}
