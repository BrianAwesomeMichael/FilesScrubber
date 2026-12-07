@echo off
rem Builds a new version and publishes it: every PC with Dumpe installed updates itself within about 6 hours.
cd /d "%~dp0"
echo This sends a new version of Dumpe to every PC that has it.
set "GO="
set /p GO=Type YES to publish: 
if /i not "%GO%"=="YES" (echo Nothing published.& pause & exit /b)
set "NOTES="
set /p NOTES=What changed, in one line (Enter to skip): 
powershell -NoProfile -ExecutionPolicy Bypass -Command "& '.\packaging\publish-update.ps1' -Notes ([string]$env:NOTES)"
pause