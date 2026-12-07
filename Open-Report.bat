@echo off
set "APP=%LOCALAPPDATA%\Programs\FilesScrubber\FilesScrubber.exe"
if exist "%APP%" (
    start "" "%APP%" /open
) else (
    echo Install the app first.
    pause
)
