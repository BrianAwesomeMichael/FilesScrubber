@echo off
cd /d "%~dp0"
rem Uses the installed copy (Install-App.bat) when there is one, so reports land where the report window looks.
set "APP=%LOCALAPPDATA%\Programs\Dumpe"
if not exist "%APP%\FilesScrubber.ps1" set "APP=%~dp0."
powershell -NoProfile -ExecutionPolicy Bypass -File "%APP%\Install-NightlyTask.ps1"
pause
