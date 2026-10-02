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

**Widgets** (right-click → Options): weather (current temperature, conditions, icon and your city, from
[Open-Meteo](https://open-meteo.com), no API key) and network traffic (current upload/download). They dock to the left
of the pins and behave like them (hover, press, tooltip, right-click menu). Hovering the weather shows a card
with the current conditions, the next 24 hours and the next 6 days.

**Placement** (right-click → Options): pins sit left of Start or left of the notification area's "Show hidden
icons" button. The weather widget can dock with the pins, sit at the left end of the taskbar, or sit left of
"Show hidden icons". Pins and widgets docked at the same button can be dragged into any order. With "show only
when hovering", the pins (and anything beyond them) stay tucked away until you point at Start or "Show hidden
icons", slide out, and stay out while the pointer is on the button or the row.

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

Pins live in `%APPDATA%\TaskbarExtension\pins.json`. Pinned shortcuts are copied to `%APPDATA%\TaskbarExtension\Pinned`,
the same way the real taskbar keeps its own copies.

The menu entry comes in two parts, because Explorer's classic menu and the Windows 11 / StartAllBack Start menu
accept different kinds of extensions: a classic handler registered in HKCU, and a packaged command registered through a
sparse package (`Package/AppxManifest.xml`). Registering that package unsigned requires **Developer Mode**; without it
only the Start menu entry is missing.

## Command line

```
TaskbarExtension pin <path>     TaskbarExtension unpin <path>
TaskbarExtension exit           TaskbarExtension --unregister
```

## Limitations

- Primary monitor and horizontal taskbars only.
- With an auto-hiding taskbar, hovering over the extension doesn't keep the taskbar open.
