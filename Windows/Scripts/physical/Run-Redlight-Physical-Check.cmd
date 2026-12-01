@echo off
setlocal
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -STA -ExecutionPolicy Bypass -File "%~dp0Test-RedlightPhysical.ps1" -ObserveInstallation
set "REDLIGHT_PHYSICAL_EXIT=%ERRORLEVEL%"
echo.
if "%REDLIGHT_PHYSICAL_EXIT%"=="0" (
    echo Redlight physical check passed.
) else (
    echo Redlight physical check did not pass. Exit code %REDLIGHT_PHYSICAL_EXIT%.
)
pause
exit /b %REDLIGHT_PHYSICAL_EXIT%
