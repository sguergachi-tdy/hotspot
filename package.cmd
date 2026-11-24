@echo off
setlocal
cd /d "%~dp0"
powershell -NoProfile -File "%~dp0package.ps1" %*
exit /b %ERRORLEVEL%
