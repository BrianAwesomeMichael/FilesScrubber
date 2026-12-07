@echo off
echo Scanning your drives... this can take a while on big drives.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0FilesScrubber.ps1" -Open %*
