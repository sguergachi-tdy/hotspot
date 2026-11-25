# NMAKE is supplied by the MSVC build tools. Input lists are prepared by build.ps1.
CXXFLAGS=/nologo /std:c++latest /permissive- /EHsc /W4 /WX /O2 /MT /Z7 /sdl /guard:cf \
 /external:anglebrackets /external:W0 \
 /DUNICODE /D_UNICODE /DWIN32_LEAN_AND_MEAN /DNOMINMAX /D_WIN32_WINNT=0x0A00
LIBS=advapi32.lib ntdll.lib wtsapi32.lib userenv.lib pdh.lib dxgi.lib
LDFLAGS=/link /DEBUG /OPT:REF /OPT:ICF /guard:cf

all: native managed

native: "$(HOTSPOT_BIN)\hotspotd.exe" "$(HOTSPOT_BIN)\hotspot_tests.exe"

managed: "$(HOTSPOT_BIN)\.build\tray-publish.stamp" obj\tray-tests.stamp

.SUFFIXES: .cpp .obj

{service\}.cpp{obj\}.obj::
    cl $(CXXFLAGS) /MP$(HS_PARALLEL) /sourceDependencies obj\dependencies\ /c $< /Foobj\ /Fdobj\compile.pdb

$(HS_OBJECTS) obj\main.obj: service build.cmd setup-msvc.cmd build.ps1 build.mak obj\msvc-toolchain.txt "$(HS_CL)"

force-dependencies:

!IF "$(HS_SKIP_NATIVE_DEPS)" != "1"
!include obj\dependencies.mak
!ENDIF

obj\hotspotd.res: service\hotspotd.rc assets\hotspot.ico build.mak
    rc /nologo /fo obj\hotspotd.res service\hotspotd.rc

obj\tests.obj: tests\tests.cpp tests build.cmd setup-msvc.cmd build.ps1 build.mak obj\msvc-toolchain.txt "$(HS_CL)"
    cl $(CXXFLAGS) /sourceDependencies obj\dependencies\ /c tests\tests.cpp /Fo$@ /Fdobj\tests.pdb

"$(HOTSPOT_BIN)\hotspotd.exe": obj\main.obj $(HS_OBJECTS) obj\hotspotd.res service build.mak "$(HS_LINK)"
    cl $(CXXFLAGS) obj\main.obj $(HS_OBJECTS) obj\hotspotd.res $(LIBS) /Fdobj\compile.pdb /Fe$@ $(LDFLAGS)

"$(HOTSPOT_BIN)\hotspot_tests.exe": obj\tests.obj $(HS_OBJECTS) build.mak "$(HS_LINK)"
    cl $(CXXFLAGS) obj\tests.obj $(HS_OBJECTS) $(LIBS) /Fdobj\tests.pdb /Fe$@ $(LDFLAGS)

"$(HOTSPOT_BIN)\.build\tray-publish.stamp": $(HS_TRAY_INPUTS) $(HS_DOTNET_CONFIG) $(HS_DOTNET_REVISION_REPAIR) $(HS_TRAY_REPAIR) assets\hotspot.ico \
                                            build.cmd setup-msvc.cmd build.ps1 build.mak obj\dotnet-sdk.txt obj\dotnet-config.txt obj\dotnet-revision.txt
    @if exist $@ del /q $@
    dotnet publish tray\HotspotTray.csproj -c Release -p:Platform=x64 -o "$(HOTSPOT_BIN)" --nologo -v quiet
    powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1 -WriteManifest app
    @echo published>$@

obj\tray-tests.stamp: $(HS_TRAY_INPUTS) $(HS_TEST_INPUTS) $(HS_DOTNET_CONFIG) $(HS_DOTNET_REVISION_REPAIR) $(HS_TEST_REPAIR) assets\hotspot.ico \
                      build.cmd setup-msvc.cmd build.ps1 build.mak obj\dotnet-sdk.txt obj\dotnet-config.txt obj\dotnet-revision.txt
    @if exist $@ del /q $@
    dotnet build tests\tray\HotspotTray.Tests.csproj -c Release -p:Platform=x64 --nologo -v quiet
    powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1 -WriteManifest tests
    @echo built>$@
