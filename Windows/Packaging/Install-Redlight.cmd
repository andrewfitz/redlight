@echo off
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install-Redlight.ps1" %*
set "REDLIGHT_SETUP_RESULT=%ERRORLEVEL%"
if not "%REDLIGHT_SETUP_RESULT%"=="0" pause
exit /b %REDLIGHT_SETUP_RESULT%
