# Macify

Gives Windows 10/11 the look and feel of macOS without replacing Windows. Everything it changes is put back when it quits.

## What it does

| Feature | Notes |
|---|---|
| **Dock** | Magnification, running dots, bounce on launch, right-click menu (windows, Keep in Dock, Hide, Quit), drag to reorder, drag up to remove, drop an .exe or shortcut to add, Downloads and Recycle Bin. **Smart** mode (default) hides it when a window is maximised or covers it, so maximised apps fill the screen; push the pointer to the bottom edge to bring it back. Also *Always show* and *Auto-hide* |
| **Menu bar** | Logo menu (About This PC, Sleep, Restart, Shut Down, Lock, Log Out), active app name with Hide/Quit, Window menu, battery, Wi-Fi, Spotlight, Control Centre, clock |
| **Control Centre** | Wi-Fi, Bluetooth, Screen Mirroring, Focus, Dark Mode, display brightness, volume, Now Playing |
| **Notification Centre** | Click the clock: date, calendar, notification list |
| **Notification banners** | Mac-style banners top-right; Windows' own pop-ups are switched off per app |
| **Spotlight** | Alt+Space: apps, settings pages, files (Windows Search index), calculator, web search |
| **Mission Control** | Ctrl+↑ or a hot corner: live thumbnails of every window |
| **Hot corners** | Mission Control, Desktop, Spotlight, Notification/Control Centre, Lock, screen saver, display sleep |
| **Mac shortcuts** | Left Alt acts as ⌘ (Alt+C/V/X/Z/Q/W/T…, Alt+Space, Alt+`, Alt+←/→ …) |
| **Appearance** | Light, Dark, or Auto (by time of day); uses SF Pro if it's installed |
| **Wallpaper** | Changes with the time of day from a folder of images |
| **Cursors and sounds** | Applies a cursor or sound pack from a folder |
| **Quick Look** | Spacebar preview in File Explorer through the free QuickLook app (one-click install) |
| **Hidden taskbar** | The taskbar stays hidden. Tray icons aren't reachable while it is (Win+B, then Enter, opens the tray) |

## Run

Download `Macify.exe` and run it. It's self-contained, so you don't need to install .NET. Settings opens the first time you run it. Run the exe again later to reopen Settings.

Settings and log: `%AppData%\Macify\`.

## If something goes wrong

- **Taskbar missing after a crash:** run Macify and quit it from Settings › General. Or go to Windows Settings › Personalisation › Taskbar › Taskbar behaviours and turn off "Automatically hide the taskbar".
- **Notification banners not showing:** check Settings › Notifications › Status. Windows must allow notification access.

## Build

```
dotnet publish src/Macify/Macify.csproj -c Release -o dist
```

GitHub Actions also builds it on every push (see `.github/workflows/build.yml`).

## Performance

Built to run at login: event-driven (no busy polling), the app catalog loads about 8 s after start at idle priority, there's no real blur on large windows, and the exe is ReadyToRun-compiled and uncompressed for a fast cold start. Expect roughly 0% CPU when idle.

## Always on

- The first time you run `Macify.exe` (from anywhere, even inside the zip) it installs itself to `%LocalAppData%\Programs\Macify`, adds a Start menu entry, and registers itself to start at login. Running a newer download later updates that copy.
- If Macify crashes it restarts itself (it stops trying after 3 crashes in 10 minutes and writes the reason to `%AppData%\Macify\macify.log`).
- When Explorer restarts or the PC wakes from sleep, Macify hides the taskbar again, re-reserves its space and checks the wallpaper.
- **Protect my wallpaper** (on by default) keeps a copy of your picture wallpaper and puts it back if the desktop turns blank.
- To stop it starting with Windows, turn off *Open Macify at login* in Settings › General.

## Launchpad (replaces Start)

Tap the Windows key (or Ctrl+Esc) and Launchpad opens instead of the Start menu: every installed app in a paged grid over your blurred wallpaper.
- **Change page**: swipe two fingers left/right on the touchpad (the pages follow your fingers, like a Mac), one mouse-wheel notch, the arrow / Page keys, or click the dots.
- **Open / close**: Windows key, the Dock icon, a hot corner, or pinch four fingers together; spread four fingers (or Esc, or click empty space) to close.
- **Rearrange**: click and hold an icon until they jiggle, then drag it; hold it at the screen edge to move it to another page. Esc or a click on empty space ends it. Your order is kept; new apps are added at the end.
- Type to search, arrow keys to move, Enter to open.
- Right-click an app: Keep in Dock, Show in File Explorer, Uninstall.
- Also in the Dock (next to File Explorer), the Apple menu, and as a hot-corner action.
- Windows-key shortcuts (Win+D, Win+E, Win+L, Win+V, Win+Shift+S…) still work. To get Start back: Settings › Keyboard › *Windows key opens* › Start menu.

Everything else Start did is already covered: power, lock and log out are in the Apple menu, along with **Recent Items**; search is Spotlight; settings is *System Settings…*.

## Animations

- Dock icons bounce until the app's window appears (also when launched from Launchpad or Spotlight).
- Dock icons grow in when an app opens and shrink away when it quits.
- Launchpad zooms and fades, Spotlight and panels fade in.
- Windows' own open/minimise animations are kept: Windows draws them and other apps can't replace them (a fake "genie" would need live window captures, which costs real performance).

## Trackpad gestures (Precision Touchpad)

| Gesture | Action |
|---|---|
| 3 or 4 fingers up | Mission Control |
| 3 or 4 fingers down | App Exposé (the front app's windows) |
| 3 or 4 fingers left / right | Next / previous desktop |
| 4-finger pinch | Launchpad |
| 4-finger spread | Show desktop (closes Launchpad if it's open) |

Macify switches Windows' own 3/4-finger swipes off (backing up your settings) and reads the touchpad itself through Raw Input. That only costs anything while fingers are on the pad. Your Windows gesture settings come back when you turn this off (Settings › Mission Control) or quit Macify. If Windows' own swipe still shows the first time, sign out and back in once. If your touchpad's data can't be read, Macify gives the gestures straight back to Windows. Keyboard: Ctrl+↑ Mission Control, Ctrl+↓ App Exposé.

## Mac-style icons

Dock and Launchpad icons get the macOS squircle tile, margin and soft shadow. Square icons are clipped to the shape; free-form icons sit on a light plate, as macOS does. Each icon is drawn once and cached. Toggle: Settings › Dock › Mac-style app icons.

## Tablet mode (360° convertibles)

Fold the screen back and Macify becomes a touch-friendly Mac (the desktop turns into Launchpad, everything finger-sized); fold it again and the laptop layout returns.

- **Home screen = Launchpad**: every app, finger-sized and centred (portrait too), in the same order as Launchpad. Swipe sideways for pages, swipe down for Search, tap to open. Touch and hold to jiggle: drag an app to rearrange (hold it at an edge to change page) or drop it on the Dock to keep it there; tap Done.
- **Dock**: only the apps you put there. Drag one up onto the home screen to take it off the Dock and place it there. It always fits the screen width.
- **App switcher**: full-screen row of big live app cards, including apps you left by going home. Swipe sideways to scroll, tap to open, flick a card up to close it, tap empty space to go home.
- **Control Centre / Notifications**: drawn larger so every control is finger-sized.
- **Home bar** over apps (turns dark over light apps, light over dark ones):
  - swipe up and let go while moving = home
  - swipe up and rest your finger = app switcher
  - short swipe up and rest = show the Dock
  - swipe left/right along the bar = switch apps
- **Windows stays out of the way**: Windows' own touch gestures are mapped onto the Mac ones instead of breaking out of the layout.
  - bottom-edge swipe that opens Start → home (Windows' touch-taskbar swipe is also turned off while tablet mode is on, and restored afterwards)
  - three-finger swipe up / Win+Tab (Task View) → Macify's app switcher
  - three-finger swipe down / Win+D (Show desktop) → home screen, with the Dock
  - the Dock always comes back on the home screen
  - set the Windows key to "Start" in Settings to keep the Start menu
- Apps open maximised. Hot corners pause.

It follows the posture Windows reports (`ConvertibleSlateMode`). If your device doesn't report it, set Settings › General › Tablet mode to Always / Never.

**Windows edge swipes**: Windows' own Notification/Widgets panels slide in from the screen edges and fight with the touch gestures. Settings › General › Windows edge swipes › Turn off (Windows asks for admin once; sign out and back in). Same as:
`reg add HKLM\SOFTWARE\Policies\Microsoft\Windows\EdgeUI /v AllowEdgeSwipe /t REG_DWORD /d 0 /f`
