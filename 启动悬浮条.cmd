@echo off
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\session-usage.ps1" -Action launch
if errorlevel 1 pause
