<h1 align="center">
  <img src="https://github.com/NeTriXoN-BoT/blackout/raw/9dec512dcc8050a937ba99f6ab593187908106e7/docs/artwork/blackout-banner.webp" width="100%" alt="Blackout — Keep your cursor and windows on the screens you’re using.">
</h1>

<p align="center">
  <a href="https://github.com/NeTriXoN-BoT/blackout/releases/latest/download/Blackout-Setup.exe"><img src="https://github.com/NeTriXoN-BoT/blackout/raw/9dec512dcc8050a937ba99f6ab593187908106e7/docs/artwork/download-windows.svg" width="236" alt="Download Blackout for Windows (64-bit installer)"></a>
</p>

**Blackout** runs in the Windows system tray. When you switch off a monitor, Blackout removes it
from your desktop so your cursor and windows stay on the screens you can see. Switch it back on
and Blackout restores its position, resolution, refresh rate and rotation.

## Get started

1. On Windows 10 or 11 (64-bit), check that **DDC/CI** is enabled in your monitor’s menu.
2. Download `Blackout-Setup.exe` above or from the [latest release](https://github.com/NeTriXoN-BoT/blackout/releases/latest) and run it. No admin rights are needed. Running a newer setup updates Blackout in place.
3. Right-click the crescent moon in the system tray to check your monitors or pause Blackout.

To uninstall, open **Settings → Apps → Installed apps**, find **Blackout** and choose **Uninstall**. Monitors Blackout switched off are reconnected first.

## How it works

Windows can keep a switched-off monitor on the desktop when its cable still reports a connection.
This is common with HDMI because the PC can keep the monitor’s ID chip powered.
Blackout checks for connected monitors every 250 ms on NVIDIA, AMD and Intel graphics.

- **Noticing "off":** every 0.25 s it asks each monitor in the desktop for its power state over
  DDC/CI (VCP `D6`): through the graphics driver on NVIDIA/AMD, otherwise through Windows' own
  monitor API (`dxva2`). Windows' path waits behind other DDC/CI tools (Monitorian, LG OnScreen
  Control): it hung ~3 s after every display change while Monitorian re-scanned. After an "off" or a
  sudden silence it re-checks every 0.1 s. Once "off" has held for 0.25 s, counted from a silence
  right before it (at least 2 "off" answers), it removes that monitor from the desktop, like Win+P
  "PC screen only" for that one screen. Measured on the AOC: about 0.2 s after its first "off"
  answer, plus ~90 ms for Windows. The monitor itself takes 0.5-1 s to report "off".
- **Noticing "on":** once a monitor is out of the desktop, only the graphics driver can still reach
  its DDC/CI line, so Blackout asks it every 0.25 s through the vendor's driver library:
  NVIDIA `nvapi64.dll` (NvAPI_I2CRead/Write), AMD `atiadlxx.dll` (ADL2_Display_DDCBlockAccess_Get),
  Intel `ControlLib.dll` (IGCL ctlI2CAccess), loaded from System32 only. When it says "on", Blackout
  puts the monitor back with **exactly the settings it had** (position, resolution, refresh rate,
  rotation, main screen). The other screens keep their current settings, so a resolution or refresh
  rate changed while it was off (by hand or by a game) stays.
- **Desktop icons:** Explorer keeps a separate icon layout per monitor combination, so icons jump to
  other screens when monitors come and go. Blackout keeps every desktop icon on the main screen:
  2.5-20 s after each monitor change, and every 5 s otherwise, stray icons are moved back (to their
  remembered place, or with auto-arrange on, to the end of the main screen's arrangement). After a
  monitor change each icon is put back once (Explorer may snap it to its grid a few pixels off).
  Places are remembered per main screen and resolution, so a game's resolution never overwrites
  them, and nothing is done while a fullscreen app is in front. When no icon moved, the check every
  5 s only reads positions. Uses the shell's IShellWindows -> IFolderView interfaces. Tray switch
  "Keep desktop icons on the main screen".

Tested on NVIDIA (RTX 5070 Ti). The AMD and Intel paths are written from the vendors' SDKs and
guarded by the self-checks below; AMD's driver loads and lists its outputs here, but no monitor
was on an AMD output yet.

Measured 27 Nov 2026 at 240 Hz: nonstop checks (13-16/s, about 25 times Blackout's rate) through
either path gave no extra late frames. The checks do not stutter games. While a fullscreen app is in
front they still slow down to one per second per monitor.

## Safety rules

- Only a clear "off/standby" answer counts. A monitor that does not answer is never disconnected.
- Before disconnecting, the graphics-driver path must see the same monitor as "off" too.
- **Self-check:** after disconnecting, the driver path must keep answering within 6 s. If it can't
  (a graphics card Blackout can't reach that way), the monitor is reconnected at once and listed in
  `unwatchable.txt`, which means it's never disconnected again. After a driver-reported "on", Windows must
  see the monitor on within 12 s, or it is listed too. Delete `unwatchable.txt` to try again.
- Nothing is disconnected while Windows has the screens asleep, for 15 s after they wake, 3 s after
  Blackout starts, 3 s after any resolution/refresh/HDR change, or 5 s after a monitor comes back.
- **Games and other fullscreen apps:** while one is in front (exclusive or borderless fullscreen, a
  fullscreen video), and for 10 s after you leave it (so a quick Alt+Tab changes nothing), no monitor
  is disconnected: every layout change makes games re-check their screens (stutters, windows jumping,
  losing fullscreen). A monitor switched off meanwhile only gets the mouse kept off it, and is
  disconnected once you leave the app. The same goes for a switched-off monitor Windows puts back by
  itself (it does that when another screen drops out or re-applies its saved layout, since the cable
  still says "connected"). Switching a monitor on reconnects it right away, also in a game.
- At least one screen always stays connected. If every screen is off, the main one stays.
- The change is never written to Windows' saved layouts. A restart, a crash or Win+P "Extend"
  always brings everything back. If Blackout crashes, it first hands its monitors back to Windows.
- Monitors you disconnected yourself (Win+P, Settings) are never touched.
- Exit/Pause in the tray menu reconnects everything Blackout disconnected.

## Tray menu

Monitor states, graphics line (`NVIDIA ✓ · AMD ✗ · Intel ✗`: ✓ = that driver runs a monitor right
now), Keep desktop icons on the main screen, Start with Windows, Pause, Open log, Exit.

CPU use (v2.1, 27 Nov 2026): about 0.06 % in Task Manager on a 32-thread CPU.

## Files

| Path | What |
| --- | --- |
| `src\` | C# source (.NET Framework 4, built with the `csc.exe` that ships with Windows) |
| `tools\MakeIcon.cs` | Draws the tray/exe icon; `build.ps1` writes it to `src\Blackout.ico` before compiling |
| `build.ps1` | Builds `app\Blackout.exe` and the installer `dist\Blackout-Setup.exe`, and updates an existing installation with it |
| `installer\` | Inno Setup script (6.7 or newer: `winget install JRSoftware.InnoSetup`) and the wizard images |
| `%LOCALAPPDATA%\Programs\Blackout\` | `Blackout.log`, `settings.txt`, `state.txt` (disconnected monitors, same boot only), `icons.txt` (remembered icon places), `unwatchable.txt` |

The setup installs per user into `%LOCALAPPDATA%\Programs\Blackout`, adds a Start menu entry and an
entry in Installed apps, and sets "Start with Windows" (the logon task "Blackout", the same switch as
in the tray menu). It closes a running Blackout the same way Exit does, so its monitors are
reconnected first; only if that takes over 20 s is it ended by force and Win+P "Extend" brings the
monitors back. Uninstalling does the same, then removes the task, the shortcut and the folder.

Command line: `Blackout.exe --quit`, `--diag [file]` (report of drivers, monitors, readings, icons;
icons by name only, no folder paths), `--autostart on|off|remove|status`.

## Limits

- Needs DDC/CI on in the monitor's menu (on by default on most monitors).
- Virtual displays (Parsec, DisplayLink, remote desktop) have no power state and are not watched.
- Duplicated (cloned) screens are not watched.

## License

MIT, see [LICENSE](LICENSE).
