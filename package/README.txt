Blackout
========

Windows keeps a switched-off monitor in the desktop when its cable still says "connected"
(typical for HDMI). The mouse and new windows then wander onto a dark screen.

Blackout fixes that by itself, for every connected monitor:
- A monitor you switch off is removed from the desktop about 2 seconds later.
- When you switch it back on, it comes back with exactly the position, resolution,
  refresh rate and rotation it had.
- Desktop icons are kept on the main screen, also after monitors come and go.
- While a game or another fullscreen app is in front, nothing is changed: a monitor
  you switch off meanwhile is removed once you leave the game.

Install:   double-click Install.cmd  (no admin rights needed)
Uninstall: double-click Uninstall.cmd

It runs in the tray (a monitor with a moon). Right-click it for:
- the state of every monitor
- Keep desktop icons on the main screen (on/off)
- Start with Windows (on/off)
- Pause, Open log, Exit

Works with NVIDIA, AMD and Intel graphics on Windows 10/11 (64-bit). The monitor needs
DDC/CI switched on in its own menu (on by default on most monitors). On a graphics card
where Blackout can't reach a disconnected monitor, it notices this the first time,
reconnects the monitor right away and leaves that monitor alone from then on.

Something not working? Run this in the install folder and send the diagnostics.txt it opens:
  %LOCALAPPDATA%\Programs\Blackout\Blackout.exe --diag
