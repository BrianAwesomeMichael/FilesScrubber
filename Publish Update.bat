@echo off
rem Builds a new version and publishes it: every PC with Dumpe installed updates itself within about 6 hours.
cd /d "%~dp0"
set /p NOTES=What changed (one line, Enter to skip):
powershell -NoProfile -ExecutionPolicy Bypass -File ".\packaging\publish-update.ps1" -Notes "%NOTES%"
pause
