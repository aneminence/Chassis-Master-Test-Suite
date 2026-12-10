@echo off
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\Verify.ps1" -BuildOnly %*
exit /b %errorlevel%
