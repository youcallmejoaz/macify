using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace Macify.Core;

/// <summary>
/// Mac-style shortcuts. The left Alt key sits where ⌘ sits on a Mac keyboard, so Left Alt + key becomes Ctrl + key
/// (Alt+C copies, Alt+Q quits, Alt+Space opens Spotlight…). Alt+Tab, Alt+F4 and AltGr keep working.
/// Runs on its own thread so slow UI work can never make Windows drop the hook.
/// </summary>
public sealed class KeyboardHook : IDisposable
{
    const ushort VK_TAB = 0x09, VK_RETURN = 0x0D, VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12, VK_ESCAPE = 0x1B, VK_SPACE = 0x20,
        VK_END = 0x23, VK_HOME = 0x24, VK_LEFT = 0x25, VK_UP = 0x26, VK_RIGHT = 0x27, VK_DOWN = 0x28, VK_BACK = 0x08, VK_DELETE = 0x2E,
        VK_SNAPSHOT = 0x2C, VK_LWIN = 0x5B, VK_LSHIFT = 0xA0, VK_RSHIFT = 0xA1, VK_LCONTROL = 0xA2, VK_RCONTROL = 0xA3,
        VK_LMENU = 0xA4, VK_RMENU = 0xA5, VK_F4 = 0x73, VK_OEM_3 = 0xC0, VK_MASK = 0xE8, VK_Y = 0x59, VK_Z = 0x5A;

    public bool MacShortcuts { get; set; }
    public bool MissionControlHotkey { get; set; }
    /// <summary>"Launchpad", "Spotlight" or "Start" (leave Windows alone).</summary>
    public string WinKeyAction { get; set; } = "Launchpad";
    bool _winDown, _winCombo;
    /// <summary>Alt+Tab shows the Mac-style app switcher instead of the Windows one.</summary>
    public bool AppSwitcher { get; set; } = true;
    bool _switching, _realAltDown;
    const ushort VK_RWIN = 0x5C;

    /// <summary>Raised on the hook thread; marshal to UI yourself.</summary>
    public event Action<string>? Command;

    Thread? _thread;
    uint _threadId;
    IntPtr _hook;
    Native.LowLevelProc? _proc;

    // state
    bool _lAltDown, _altPassedThrough, _altUsed, _ctrlDown, _shiftDown;
    readonly HashSet<uint> _swallowedKeys = new();

    public void Start()
    {
        if (_thread != null) return;
        _thread = new Thread(Run) { IsBackground = true, Name = "Macify keyboard" };
        _thread.Start();
    }

    void Run()
    {
        _threadId = Native.GetCurrentThreadId();
        _proc = Proc;
        _hook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, _proc, Native.GetModuleHandle(null), 0);
        if (_hook == IntPtr.Zero) { Log.Info("keyboard hook failed: " + Marshal.GetLastWin32Error()); return; }
        while (Native.GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0) { }
        Native.UnhookWindowsHookEx(_hook);
    }

    /// <summary>Lift Shift (held physically) so the injected chord isn't seen with Shift.</summary>
    static void ReleaseShift() => Native.Send(Native.Key(VK_LSHIFT, true), Native.Key(VK_RSHIFT, true));

    public void Dispose()
    {
        if (_threadId != 0) Native.PostThreadMessage(_threadId, 0x0012 /*WM_QUIT*/, IntPtr.Zero, IntPtr.Zero);
        _thread = null;
    }

    IntPtr Proc(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code < 0) return Native.CallNextHookEx(_hook, code, wParam, lParam);
        try
        {
            var k = Marshal.PtrToStructure<Native.KBDLLHOOKSTRUCT>(lParam);
            if ((k.flags & Native.LLKHF_INJECTED) != 0) return Native.CallNextHookEx(_hook, code, wParam, lParam);
            int msg = wParam.ToInt32();
            bool down = msg is Native.WM_KEYDOWN or Native.WM_SYSKEYDOWN;
            if (Handle(k.vkCode, down)) return new IntPtr(1);
        }
        catch { }
        return Native.CallNextHookEx(_hook, code, wParam, lParam);
    }

    /// <summary>Keys while the app switcher is up (Alt held). Always swallowed.</summary>
    bool SwitcherKey(uint vk)
    {
        _swallowedKeys.Add(vk);
        switch (vk)
        {
            case VK_TAB: _switching = true; Command?.Invoke(_shiftDown ? "SwitchPrev" : "SwitchNext"); break;
            case VK_RIGHT: Command?.Invoke("SwitchNext"); break;
            case VK_LEFT: case VK_OEM_3: Command?.Invoke("SwitchPrev"); break;
            case VK_ESCAPE: _switching = false; Command?.Invoke("SwitchCancel"); break;
            case 0x51: Command?.Invoke("SwitchQuit"); break;  // Q
            case 0x48: Command?.Invoke("SwitchHide"); break;  // H
        }
        return true;
    }

    /// <summary>Returns true to swallow the key.</summary>
    bool Handle(uint vk, bool down)
    {
        // A lone tap of the Windows key opens Launchpad instead of Start. Win + anything (Win+D, Win+E, Win+L…) is untouched.
        if (vk is VK_LWIN or VK_RWIN && WinKeyAction != "Start")
        {
            if (down)
            {
                if (!_winDown) { _winDown = true; _winCombo = false; }
                return false;
            }
            _winDown = false;
            if (_winCombo) return false;
            // slip an unassigned key in before the release so Windows sees a "combo" and doesn't open Start
            Native.Send(Native.Key(VK_MASK, false), Native.Key(VK_MASK, true), Native.Key((ushort)vk, true));
            Command?.Invoke(WinKeyAction);
            return true;
        }
        if (_winDown && down) _winCombo = true;
        if (vk == VK_ESCAPE && _ctrlDown && WinKeyAction != "Start" && !_lAltDown)
        {
            if (down) Command?.Invoke(WinKeyAction); // Ctrl+Esc is the other way into Start
            return true;
        }

        if (vk is VK_LCONTROL or VK_RCONTROL) _ctrlDown = down;
        if (vk is VK_LSHIFT or VK_RSHIFT) _shiftDown = down;

        // Ctrl+Up → Mission Control (same as macOS)
        if (MissionControlHotkey && vk == VK_UP && _ctrlDown && !_lAltDown)
        {
            if (down) Command?.Invoke("MissionControl");
            return true;
        }

        if (!MacShortcuts)
        {
            // Alt is a normal Alt here; only Alt+Tab is taken over
            if (!down && _swallowedKeys.Remove(vk)) return true;
            if (!AppSwitcher) return false;
            if (vk == VK_LMENU)
            {
                if (down) { _realAltDown = true; return false; }
                _realAltDown = false;
                if (!_switching) return false;
                _switching = false;
                Command?.Invoke("SwitchCommit");
                // mask key first so the app doesn't treat the Alt release as "open the menu bar"
                Native.Send(Native.Key(VK_MASK, false), Native.Key(VK_MASK, true), Native.Key(VK_MENU, true));
                return true;
            }
            if (_realAltDown && down && (vk == VK_TAB || _switching)) return SwitcherKey(vk);
            return false;
        }

        // swallow key-ups of keys we already turned into something else
        if (!down && _swallowedKeys.Remove(vk)) return true;

        if (vk == VK_LMENU)
        {
            if (down)
            {
                if (_lAltDown) return !_altPassedThrough; // auto-repeat
                _lAltDown = true; _altPassedThrough = false; _altUsed = false;
                return true; // hold back until we know what it's combined with
            }
            _lAltDown = false;
            if (_switching) { _switching = false; Command?.Invoke("SwitchCommit"); return true; }
            if (_altPassedThrough) { Native.Send(Native.Key(VK_MENU, true)); return true; }
            if (!_altUsed) Native.Send(Native.Key(VK_MENU, false), Native.Key(VK_MENU, true)); // plain tap: keep Windows behaviour
            return true;
        }

        if (!_lAltDown || !down) return false;
        if (_altPassedThrough) return false; // already acting as a real Alt (e.g. Alt+Tab in progress)

        // other modifiers pressed while ⌘ is held (⌘⇧Z, ⌘⌃F…) just pass through; Alt stays held back
        if (vk is VK_LSHIFT or VK_RSHIFT or VK_LCONTROL or VK_RCONTROL or VK_LWIN or 0x5C) return false;

        // ⌘Tab: Mac app switcher
        if (AppSwitcher && (vk == VK_TAB || _switching)) { _altUsed = true; return SwitcherKey(vk); }

        // keys that must keep real Alt behaviour: Alt+Tab, Alt+F4, Alt+Esc, Alt+Enter, F-keys
        bool passthrough = vk is VK_TAB or VK_ESCAPE or VK_RETURN or (>= 0x70 and <= 0x87) or VK_RMENU;
        if (passthrough)
        {
            Native.Send(Native.Key(VK_MENU, false));
            _altPassedThrough = true; _altUsed = true;
            return false;
        }

        _altUsed = true;
        _swallowedKeys.Add(vk);
        ushort v = (ushort)vk;
        switch (vk)
        {
            case VK_SPACE: Command?.Invoke("Spotlight"); return true;
            case 0x51: Native.Chord(VK_MENU, VK_F4); return true;                          // ⌘Q quit
            case 0x48: case 0x4D: Command?.Invoke("Minimize"); return true;               // ⌘H / ⌘M
            case VK_OEM_3: Command?.Invoke("NextWindowOfApp"); return true;               // ⌘`
            case 0xBC: if (!_shiftDown) { Command?.Invoke("AppSettings"); } return true;   // ⌘, (Ctrl+, in apps that support it)
            case VK_LEFT: Native.Chord(_shiftDown ? new[] { VK_SHIFT, VK_HOME } : new[] { VK_HOME }); return true;
            case VK_RIGHT: Native.Chord(_shiftDown ? new[] { VK_SHIFT, VK_END } : new[] { VK_END }); return true;
            case VK_UP: Native.Chord(_shiftDown ? new[] { VK_CONTROL, VK_SHIFT, VK_HOME } : new[] { VK_CONTROL, VK_HOME }); return true;
            case VK_DOWN: Native.Chord(_shiftDown ? new[] { VK_CONTROL, VK_SHIFT, VK_END } : new[] { VK_CONTROL, VK_END }); return true;
            case VK_BACK: Native.Chord(VK_SHIFT, VK_HOME); Native.Chord(VK_BACK); return true; // delete to line start
            case 0x33 when _shiftDown: ReleaseShift(); Native.Chord(VK_LWIN, VK_SNAPSHOT); return true;     // ⌘⇧3 full screenshot
            case 0x34 when _shiftDown: case 0x35 when _shiftDown: ReleaseShift(); Native.Chord(VK_LWIN, VK_SHIFT, 0x53); return true; // ⌘⇧4/5 snip
            case VK_Z when _shiftDown: ReleaseShift(); Native.Chord(VK_CONTROL, VK_Y); return true;          // ⌘⇧Z redo
        }

        // Generic: ⌘ + letter/digit/punctuation → Ctrl + same (keeps Shift)
        bool mappable = vk is (>= 0x30 and <= 0x39) or (>= 0x41 and <= 0x5A) or (>= 0xBA and <= 0xC0) or (>= 0xDB and <= 0xDF)
                        or VK_DELETE or 0x6B or 0x6D or 0xBB or 0xBD;
        if (mappable)
        {
            Native.Chord(VK_CONTROL, v); // if Shift is physically held it still applies (⌘⇧T → Ctrl+Shift+T)
            return true;
        }

        // anything else: behave like a normal Alt chord
        _swallowedKeys.Remove(vk);
        Native.Send(Native.Key(VK_MENU, false));
        _altPassedThrough = true;
        return false;
    }
}
