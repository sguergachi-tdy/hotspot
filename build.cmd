@echo off
rem Builds the collector and tray, then runs their tests.
rem Requirements: MSVC x64 build tools, .NET 9 SDK, and PowerShell.
setlocal
cd /d "%~dp0"

set "VSWHERE=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe"
set "VCVARS="
for /f "usebackq delims=" %%i in (`"%VSWHERE%" -all -products * -version 16.7 -property installationPath`) do if not defined VCVARS if exist "%%i\VC\Auxiliary\Build\vcvars64.bat" set "VCVARS=%%i\VC\Auxiliary\Build\vcvars64.bat"
if not defined VCVARS (echo MSVC 2019 16.7 or later x64 build tools not found & exit /b 1)
call "%VCVARS%" >nul || exit /b 1

powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1 %*
exit /b %ERRORLEVEL%
