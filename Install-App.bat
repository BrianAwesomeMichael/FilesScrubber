@echo off
rem Builds the installer from this folder's code and installs it on this PC (no admin needed).
cd /d "%~dp0"
powershell -NoProfile -ExecutionPolicy Bypass -Command "$s = & '.\packaging\build-installer.ps1' | Select-Object -Last 1; if ($s -and (Test-Path $s)) { Start-Process $s -Wait; Write-Host 'Installed. Dumpe is in the Start Menu and the tray.' -ForegroundColor Green } else { exit 1 }"
pause
