# Taskbar Extension

Extra "pinned" icons for a **centered** Windows taskbar that sit to the left of the Start button and grow leftwards.

- Right-click any file, folder or shortcut (including Start menu entries) and choose **Pin to taskbar extension**
  (it sits right below "Pin to taskbar" and turns into **Unpin** for pinned items), or drag it onto the extension.
- Icons behave like pinned taskbar buttons: hover highlight, press animation, tooltip, drag to reorder.
  Launched apps show up on the regular taskbar as usual.
- Drop a document onto a pinned app to open it with that app.
- Right-click an icon for the menu (open, run as administrator, open file location, unpin, autostart, exit).
  Shift+right-click shows the full Explorer context menu. Ctrl+Shift+click runs as administrator.
- Follows the light/dark taskbar theme, DPI, Start button movement and Explorer restarts, and hides behind
  full-screen apps.

**Widgets** (right-click → Options…): weather (current temperature, conditions, icon and your city, from
[Open-Meteo](https://open-meteo.com), no API key) and network traffic (current upload/download). They dock to the left
of the pins and behave like them (hover, press, tooltip, right-click menu). Hovering the weather shows a card
with the current conditions, the next 24 hours and the next 6 days.

**Options** (click the tray icon, right-click → Options…, or `TaskbarExtension options`) open as a glass card in the
middle of the screen, and afterwards wherever you last left it. Pins
sit left of Start, left of the notification area's "Show hidden icons" button, or at the left end of the taskbar.
The weather widget can dock with the pins, sit at the left end of the taskbar, or sit left of "Show hidden icons".
Pins and widgets sharing a spot can be dragged into any order.

Pins can stay tucked away and grow out when you point at their button (optionally only once you move from the
button onto where they go), while a key such as Left Ctrl is held on its own (anywhere, over their button, or
over the taskbar), or either. **Key bars** are extra rows of pins with their own key: holding it grows that bar
out in place of the main one. Under Options → Key bars each bar shows its icons in order: drag them to reorder, or
onto another bar to move them (or right-click a pin → Move to bar). Each bar keeps its own order.

With several monitors, each monitor's taskbar gets the same pins and widgets. Under Options → General → Monitors,
choose per monitor (the main one included) whether it shows the pinned icons and the widgets, and give it its own
position for the icons and the weather if it shouldn't follow the general one. Each one grows out when you
hover its own taskbar, hides behind full-screen apps on its own monitor, and can be rearranged or pinned to like
the main one.

Under **Appearance**, pick any installed font for the widgets, weather card and options (Segoe UI by default), and
the size of the pinned icons and the weather icon.

Built and tested with StartAllBack, where the Start button is a real window. On the stock Windows 11 taskbar
it falls back to UI Automation to locate Start.

## Install

Run **`TaskbarExtension-Setup.exe`**. It installs for your user account only (no administrator rights) to
`%LOCALAPPDATA%\Programs\TaskbarExtension`, includes the .NET runtime, and adds an entry to *Apps & features*
for uninstalling. Running a newer setup over an existing install updates it and keeps your pins and settings.

Silent: `TaskbarExtension-Setup.exe --quiet` and `TaskbarExtension.exe --uninstall --quiet`.

## Build

Requires the .NET 10 SDK and the MSVC C++ build tools (for the Explorer menu handler in `ShellExt/`).

```powershell
.\build-setup.ps1        # -> dist\TaskbarExtension-Setup.exe (self-contained single file)
.\install.ps1            # dev loop: framework-dependent build installed to the same folder
.\install.ps1 -Uninstall
```

The setup program is the app itself: published as one self-contained file and named `*Setup*.exe`, it runs as the
installer, copies itself into place and unpacks the menu handler DLL and package manifest it embeds (`Setup.cs`).

Pins live in `%APPDATA%\TaskbarExtension\pins.json`. The app icon is drawn by `tools/make-icon.py` (Pillow), which writes `app.ico` and the package logos.

Pinned shortcuts are copied to `%APPDATA%\TaskbarExtension\Pinned`,
the same way the real taskbar keeps its own copies.

The menu entry comes in two parts, because Explorer's classic menu and the Windows 11 / StartAllBack Start menu
accept different kinds of extensions: a classic handler registered in HKCU, and a packaged command registered through a
sparse package (`Package/AppxManifest.xml`). Registering that package unsigned requires **Developer Mode**; without it
only the Start menu entry is missing.

## Command line

```
TaskbarExtension pin <path>     TaskbarExtension unpin <path>
TaskbarExtension options        TaskbarExtension exit
TaskbarExtension --unregister
```

## Limitations

- Horizontal taskbars only.
- With an auto-hiding taskbar, hovering over the extension doesn't keep the taskbar open.
