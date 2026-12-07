@echo off
rem Copies the last build (E:\build\Dumpe\package) to Dropbox\Builds\Dumpe\latest, to try on another PC.
cd /d "%~dp0"
powershell -NoProfile -ExecutionPolicy Bypass -File "E:\Dropbox (Personal)\Art_Misc\scripts\Programs\Manager\tools\Copy-BuildToDropbox.ps1" -App Dumpe -From "E:\build\Dumpe\package" -Repo "%~dp0."
pause
