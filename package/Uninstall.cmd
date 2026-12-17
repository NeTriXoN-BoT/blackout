@echo off
rem Removes Blackout (monitors it disconnected are reconnected first).
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0uninstall.ps1"
pause
