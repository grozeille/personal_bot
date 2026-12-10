@echo off
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Appairer-MuseWsl.ps1" %*
exit /b %ERRORLEVEL%
