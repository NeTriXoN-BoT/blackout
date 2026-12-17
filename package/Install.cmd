@echo off
rem Installs Blackout for this Windows user and starts it.
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1"
pause
