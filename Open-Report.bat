@echo off
set "APP=%LOCALAPPDATA%\Programs\Dumpe\Dumpe.exe"
if exist "%APP%" (
    start "" "%APP%" /open
) else (
    echo Install the app first.
    pause
)
