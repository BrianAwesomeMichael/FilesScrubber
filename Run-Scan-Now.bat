@echo off
cd /d "%~dp0"
rem Uses the installed copy (Install-App.bat) when there is one, so reports land where the report window looks.
set "APP=%LOCALAPPDATA%\Programs\Dumpe"
if not exist "%APP%\FilesScrubber.ps1" set "APP=%~dp0."
echo Scanning your drives... this can take a while on big drives.
powershell -NoProfile -ExecutionPolicy Bypass -File "%APP%\FilesScrubber.ps1" -Open %*
pause
