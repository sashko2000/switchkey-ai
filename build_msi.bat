@echo off
rem Builds the app and the installer: dist\KeyboardSwitcher-<version>-win-x64.msi
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0build.ps1" -Msi
pause
