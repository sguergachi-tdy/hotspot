@echo off
rem Builds hotspotd.exe (C++), runs unit tests, then builds HotspotTray.exe (C#).
rem Output: bin\   Requirements: MSVC x64 build tools, .NET 9 SDK.
setlocal
cd /d "%~dp0"

set "VSWHERE=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe"
for /f "usebackq delims=" %%i in (`"%VSWHERE%" -all -products * -property installationPath`) do if exist "%%i\VC\Auxiliary\Build\vcvars64.bat" set "VCVARS=%%i\VC\Auxiliary\Build\vcvars64.bat"
if not defined VCVARS (echo MSVC x64 build tools not found & exit /b 1)
call "%VCVARS%" >nul || exit /b 1

if not exist bin mkdir bin
if not exist obj mkdir obj

set CXXFLAGS=/nologo /std:c++latest /permissive- /EHsc /W4 /WX /O2 /MT /Zi /sdl /guard:cf ^
 /external:anglebrackets /external:W0 ^
 /DUNICODE /D_UNICODE /DWIN32_LEAN_AND_MEAN /DNOMINMAX /D_WIN32_WINNT=0x0A00
set LIBS=advapi32.lib ntdll.lib wtsapi32.lib userenv.lib
set LDFLAGS=/link /DEBUG /OPT:REF /OPT:ICF /guard:cf

cl %CXXFLAGS% /c service\*.cpp /Foobj\ /Fdobj\ || exit /b 1

set OBJS=
for %%f in (obj\*.obj) do if /i not "%%~nf"=="main" if /i not "%%~nf"=="tests" call set "OBJS=%%OBJS%% %%f"

cl %CXXFLAGS% tests\tests.cpp %OBJS% %LIBS% /Foobj\ /Fdobj\ /Febin\hotspot_tests.exe %LDFLAGS% || exit /b 1
bin\hotspot_tests.exe || exit /b 1

rc /nologo /fo obj\hotspotd.res service\hotspotd.rc || exit /b 1
cl %CXXFLAGS% obj\main.obj %OBJS% obj\hotspotd.res %LIBS% /Fdobj\ /Febin\hotspotd.exe %LDFLAGS% || exit /b 1

dotnet publish tray\HotspotTray.csproj -c Release -o bin --nologo -v quiet || exit /b 1
dotnet run --project tests\tray\HotspotTray.Tests.csproj -c Release --no-launch-profile || exit /b 1

echo.
echo Build OK: bin\hotspotd.exe, bin\HotspotTray.exe
