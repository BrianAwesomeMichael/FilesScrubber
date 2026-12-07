@echo off
rem Copies the last build (E:\build\FilesScrubber\package) to Dropbox\Builds\FilesScrubber\latest, to try on another PC.
cd /d "%~dp0"
powershell -NoProfile -ExecutionPolicy Bypass -File "E:\Dropbox (Personal)\Art_Misc\scripts\Programs\Manager\tools\Copy-BuildToDropbox.ps1" -App FilesScrubber -From "E:\build\FilesScrubber\package" -Repo "%~dp0."
pause
