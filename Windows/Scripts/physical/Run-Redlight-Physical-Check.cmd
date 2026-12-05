@echo off
setlocal
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -STA -ExecutionPolicy Bypass -File "%~dp0Start-RedlightPhysical.ps1"
set "REDLIGHT_PHYSICAL_EXIT=%ERRORLEVEL%"
echo.
if "%REDLIGHT_PHYSICAL_EXIT%"=="0" (
    echo Redlight automated checks completed. See the results for observations.
) else if "%REDLIGHT_PHYSICAL_EXIT%"=="2" (
    echo No test ran.
) else (
    echo Redlight physical check did not pass. Exit code %REDLIGHT_PHYSICAL_EXIT%.
)
pause
exit /b %REDLIGHT_PHYSICAL_EXIT%
