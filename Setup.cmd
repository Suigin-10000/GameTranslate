@echo off
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Setup.ps1"
if errorlevel 1 (
    echo.
    echo Setup failed. See README.md and the error above.
    pause
    exit /b 1
)
echo.
echo Setup complete. You can close this window.
pause
