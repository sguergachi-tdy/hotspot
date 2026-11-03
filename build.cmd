@echo off
rem Builds the collector and tray, then runs their tests.
rem Requirements: MSVC x64 build tools, .NET 9 SDK, and PowerShell.
setlocal
cd /d "%~dp0"

call "%~dp0setup-msvc.cmd" || exit /b 1

powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1 %*
exit /b %ERRORLEVEL%
