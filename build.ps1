param([switch] $DryRun, [ValidateSet('app', 'tests')] [string] $WriteManifest)

$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

# NMAKE needs a quoted list of source files and directories, excluding generated outputs.
function Get-SourceInputs([string] $root) {
    $pending = [System.Collections.Generic.Stack[System.IO.DirectoryInfo]]::new()
    $pending.Push((Get-Item -LiteralPath $root))
    while ($pending.Count -gt 0) {
        $directory = $pending.Pop()
        '"' + $directory.FullName + '"'
        foreach ($file in Get-ChildItem -LiteralPath $directory.FullName -File -Force) {
            '"' + $file.FullName + '"'
        }
        foreach ($child in Get-ChildItem -LiteralPath $directory.FullName -Directory -Force) {
            if ($child.Name -notin @('bin', 'obj')) { $pending.Push($child) }
        }
    }
}

# Changing toolchains invalidates cached outputs, even if the new tool is older.
function Update-Marker([string] $path, [string] $value) {
    if (-not (Test-Path -LiteralPath $path) -or [IO.File]::ReadAllText($path) -ne $value) {
        [IO.File]::WriteAllText($path, $value, [Text.UTF8Encoding]::new($false))
    }
}

# Use the compiler's transitive include list, not a guessed subset of the headers.
function Get-DependencyRules([IO.FileInfo] $source, [string] $target) {
    $report = Join-Path 'obj\dependencies' ($source.Name + '.json')
    if (-not (Test-Path -LiteralPath $report)) {
        return "$target`: force-dependencies"
    }
    try {
        $data = [IO.File]::ReadAllText((Resolve-Path -LiteralPath $report).Path) | ConvertFrom-Json
        if ($data.Data.Source -ne $source.FullName -or $data.Data.Includes -isnot [array]) {
            throw 'The report does not describe this source.'
        }
        $rules = [System.Collections.Generic.List[string]]::new()
        $rules.Add("$target`: `"$($source.FullName)`"")
        foreach ($include in $data.Data.Includes) {
            if ($include -isnot [string] -or -not [IO.Path]::IsPathRooted($include)) {
                throw 'The report contains an invalid include path.'
            }
            if (-not $script:includeExists.ContainsKey($include)) {
                $script:includeExists[$include] = [IO.File]::Exists($include)
            }
            if (-not $script:includeExists[$include]) {
                $rules.Add("$target`: force-dependencies")
                continue
            }
            $rules.Add("$target`: `"$include`"")
        }
        return $rules
    } catch {
        Write-Warning "Cannot read compiler dependencies for $($source.Name); recompiling: $_"
        return "$target`: force-dependencies"
    }
}

# Record every published file, including the Copilot runtime's nested assets.
function Write-OutputManifest([string] $directory, [string] $manifest, [string[]] $excluded) {
    $root = [IO.Path]::GetFullPath($directory).TrimEnd('\') + '\'
    $files = @(Get-ChildItem -LiteralPath $root -File -Force -Recurse | ForEach-Object {
        $relative = $_.FullName.Substring($root.Length)
        if (-not $relative.StartsWith('.build\', [StringComparison]::OrdinalIgnoreCase) -and
            $excluded -notcontains $relative) { $relative }
    })
    $json = ConvertTo-Json -InputObject $files -Compress
    $temporary = "$manifest.tmp"
    [IO.File]::WriteAllText($temporary, $json, [Text.UTF8Encoding]::new($false))
    Move-Item -LiteralPath $temporary -Destination $manifest -Force
}

# An incomplete or invalid manifest forces a rebuild instead of treating broken output as current.
function Test-OutputManifest([string] $directory, [string] $manifest, [string[]] $required) {
    if (-not (Test-Path -LiteralPath $manifest)) { return $false }
    try {
        $json = [IO.File]::ReadAllText([IO.Path]::GetFullPath($manifest))
        if (-not $json.TrimStart().StartsWith('[')) { throw 'Expected an array of output paths.' }
        # Windows PowerShell 5 emits a JSON array as one object; flatten it for both supported versions.
        $files = @(ConvertFrom-Json -InputObject $json | ForEach-Object { $_ })
        foreach ($name in $required) {
            if ($files -notcontains $name) { return $false }
        }
        $root = [IO.Path]::GetFullPath($directory).TrimEnd('\') + '\'
        foreach ($name in $files) {
            if ($name -isnot [string] -or [string]::IsNullOrWhiteSpace($name) -or [IO.Path]::IsPathRooted($name)) {
                throw 'The manifest contains an invalid output path.'
            }
            $path = [IO.Path]::GetFullPath((Join-Path $root $name))
            if (-not $path.StartsWith($root, [StringComparison]::OrdinalIgnoreCase)) {
                throw 'The manifest contains an output outside its directory.'
            }
            if (-not [IO.File]::Exists($path)) { return $false }
        }
        return $true
    } catch {
        Write-Warning "Cannot read output manifest $manifest; rebuilding: $_"
        return $false
    }
}

# Hash without relying on PowerShell module discovery in an inherited MSVC environment.
function Get-FileDigest([string] $path) {
    $hasher = [Security.Cryptography.SHA256]::Create()
    try {
        $stream = [IO.File]::OpenRead($path)
        try {
            return [Convert]::ToBase64String($hasher.ComputeHash($stream))
        } finally {
            $stream.Dispose()
        }
    } finally {
        $hasher.Dispose()
    }
}

# Refresh dependency rules after compiler reports are created or repaired.
function Update-Dependencies([IO.FileInfo[]] $sources) {
    $script:includeExists = @{}
    $rules = foreach ($source in $sources) {
        Get-DependencyRules $source ('obj\' + $source.BaseName + '.obj')
    }
    $rules += Get-DependencyRules (Get-Item 'tests\tests.cpp') 'obj\tests.obj'
    Update-Marker 'obj\dependencies.mak' (($rules -join "`r`n") + "`r`n")
}

# Builds and tests use separate processes and outputs.
function Start-Command([string] $name, [string] $path, [string] $arguments) {
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = [IO.Path]::GetFullPath($path)
    $start.Arguments = $arguments
    $start.WorkingDirectory = $PSScriptRoot
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $process = [Diagnostics.Process]::new()
    $process.StartInfo = $start
    $started = $false
    try {
        $started = $process.Start()
        if (-not $started) { throw "Cannot start $name." }
        return [PSCustomObject]@{
            Name = $name
            Process = $process
            Output = $process.StandardOutput.ReadToEndAsync()
            ErrorOutput = $process.StandardError.ReadToEndAsync()
        }
    } catch {
        if ($started) { $process.WaitForExit() }
        $process.Dispose()
        throw
    }
}

# Drain both redirected streams while the child runs, then report its exit and duration.
function Wait-Command([PSCustomObject] $command) {
    $command.Process.WaitForExit()
    $seconds = ($command.Process.ExitTime - $command.Process.StartTime).TotalSeconds
    [Console]::Out.WriteLine(('{0} ({1:N1}s):' -f $command.Name, $seconds))
    [Console]::Out.Write($command.Output.GetAwaiter().GetResult())
    [Console]::Error.Write($command.ErrorOutput.GetAwaiter().GetResult())
    if ($command.Process.ExitCode -ne 0) {
        [Console]::Error.WriteLine("$($command.Name) exited with code $($command.Process.ExitCode).")
    }
    return $command.Process.ExitCode
}

if (-not $env:HOTSPOT_BIN) { $env:HOTSPOT_BIN = 'bin' }
$output = [IO.Path]::GetFullPath($env:HOTSPOT_BIN)
if ($output.Length -gt [IO.Path]::GetPathRoot($output).Length) { $output = $output.TrimEnd('\') }
$env:HOTSPOT_BIN = $output
$testOutput = [IO.Path]::GetFullPath('tests\tray\bin\x64\Release\net9.0-windows')
if ($WriteManifest -eq 'app') {
    Write-OutputManifest $output (Join-Path $output '.build\published-assets.json') @(
        'hotspotd.exe', 'hotspotd.pdb', 'hotspot_tests.exe', 'hotspot_tests.pdb')
    exit 0
}
if ($WriteManifest -eq 'tests') {
    Write-OutputManifest $testOutput 'obj\tray-test-assets.json' @()
    exit 0
}
New-Item -ItemType Directory -Force -Path obj, 'obj\dependencies', (Join-Path $env:HOTSPOT_BIN '.build') | Out-Null

$env:HS_SKIP_NATIVE_DEPS = ''
$env:HS_CL = Join-Path $env:VCToolsInstallDir 'bin\Hostx64\x64\cl.exe'
$env:HS_LINK = Join-Path $env:VCToolsInstallDir 'bin\Hostx64\x64\link.exe'
$nmake = Join-Path $env:VCToolsInstallDir 'bin\Hostx64\x64\nmake.exe'
if (-not (Test-Path -LiteralPath $env:HS_CL) -or -not (Test-Path -LiteralPath $env:HS_LINK) -or
    -not (Test-Path -LiteralPath $nmake)) {
    throw 'MSVC compiler, linker or NMAKE not found after environment setup.'
}
$toolchain = @($env:VCToolsInstallDir, $env:WindowsSdkDir, $env:WindowsSDKVersion) -join "`n"
Update-Marker 'obj\msvc-toolchain.txt' $toolchain

$sdk = & dotnet --version
if ($LASTEXITCODE -ne 0) { throw 'Unable to determine the .NET SDK version.' }
Update-Marker 'obj\dotnet-sdk.txt' $sdk.Trim()

# The SDK embeds the Git revision in assembly metadata, so a commit invalidates both managed outputs.
$env:HS_DOTNET_REVISION_REPAIR = ''
$revision = ''
if (Test-Path -LiteralPath '.git') {
    $git = Get-Command git.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($git) {
        $revision = & $git.Source rev-parse --verify HEAD 2>$null
    }
    if (-not $git -or $LASTEXITCODE -ne 0) {
        Write-Warning 'Cannot determine the Git revision; rebuilding managed outputs to keep version metadata current.'
        $env:HS_DOTNET_REVISION_REPAIR = 'force-dependencies'
        $revision = ''
    }
}
Update-Marker 'obj\dotnet-revision.txt' $revision

$sources = @(Get-ChildItem service -Filter '*.cpp' -File | Sort-Object Length -Descending)
$maxCompilerProcesses = 12
$env:HS_PARALLEL = [string][Math]::Min($maxCompilerProcesses, [Environment]::ProcessorCount)
$env:HS_OBJECTS = ($sources |
    Where-Object BaseName -ne 'main' |
    ForEach-Object { 'obj\' + $_.BaseName + '.obj' }) -join ' '
Update-Dependencies $sources
$env:HS_TRAY_INPUTS = (Get-SourceInputs 'tray') -join ' '
$env:HS_TEST_INPUTS = (Get-SourceInputs 'tests\tray') -join ' '
$configFiles = @('global.json', 'NuGet.config', '.editorconfig', '.globalconfig', 'Directory.Build.props',
    'Directory.Build.targets', 'Directory.Packages.props', 'tests\NuGet.config', 'tests\.editorconfig',
    'tests\.globalconfig', 'tests\Directory.Build.props', 'tests\Directory.Build.targets',
    'tests\Directory.Packages.props') |
    Where-Object { Test-Path -LiteralPath $_ }
Update-Marker 'obj\dotnet-config.txt' ($configFiles -join "`n")
$env:HS_DOTNET_CONFIG = ($configFiles |
    ForEach-Object { '"' + (Resolve-Path -LiteralPath $_).Path + '"' }) -join ' '

$appFiles = @('HotspotTray.exe', 'HotspotTray.dll', 'HotspotTray.deps.json', 'HotspotTray.runtimeconfig.json')
$publishedFiles = Join-Path $env:HOTSPOT_BIN '.build\published-assets.json'
$missingApp = -not (Test-OutputManifest $env:HOTSPOT_BIN $publishedFiles $appFiles)
$env:HS_TRAY_REPAIR = if ($missingApp) { 'force-dependencies' } else { '' }
$testFiles = @('HotspotTray.Tests.exe', 'HotspotTray.Tests.dll', 'HotspotTray.Tests.deps.json',
    'HotspotTray.Tests.runtimeconfig.json')
$missingTests = -not (Test-OutputManifest $testOutput 'obj\tray-test-assets.json' $testFiles)
$env:HS_TEST_REPAIR = if ($missingTests) { 'force-dependencies' } else { '' }

if ($DryRun) {
    & $nmake /nologo /n /f build.mak
    if ($LASTEXITCODE -eq 0) { Write-Output 'Would run collector and tray tests in parallel.' }
    exit $LASTEXITCODE
}

$commands = [System.Collections.Generic.List[object]]::new()
try {
    $collectorTarget = '"' + (Join-Path $env:HOTSPOT_BIN 'hotspotd.exe') + '"'
    $testsTarget = '"' + (Join-Path $env:HOTSPOT_BIN 'hotspot_tests.exe') + '"'
    $nativeBuild = Start-Command 'Collector build' $nmake "/nologo /f build.mak $collectorTarget"
    $commands.Add($nativeBuild)
    $testObjectBuild = Start-Command 'Collector test compile' $nmake '/nologo /f build.mak obj\tests.obj'
    $commands.Add($testObjectBuild)
    $trayBuild = Start-Command 'Tray build' $nmake '/nologo /f build.mak HS_SKIP_NATIVE_DEPS=1 managed'
    $commands.Add($trayBuild)
    $failed = $false
    foreach ($command in @($nativeBuild, $testObjectBuild)) {
        if ((Wait-Command $command) -ne 0) { $failed = $true }
    }
    $nativeTests = $null
    if (-not $failed) {
        Update-Dependencies $sources
        $testLink = Start-Command 'Collector test link' $nmake "/nologo /f build.mak $testsTarget"
        $commands.Add($testLink)
        if ((Wait-Command $testLink) -ne 0) {
            $failed = $true
        } else {
            $nativeTests = Start-Command 'Collector tests' (Join-Path $env:HOTSPOT_BIN 'hotspot_tests.exe') ''
            $commands.Add($nativeTests)
        }
    }
    if ((Wait-Command $trayBuild) -ne 0) { $failed = $true }
    $trayTests = $null
    if (-not $failed) {
        $publishedAssembly = Join-Path $output 'HotspotTray.dll'
        $testedAssembly = Join-Path $testOutput 'HotspotTray.dll'
        $publishedHash = Get-FileDigest $publishedAssembly
        $testedHash = Get-FileDigest $testedAssembly
        if ($publishedHash -ne $testedHash) {
            Write-Warning 'The published tray differs from the test assembly; rebuilding both before running tests.'
            Remove-Item -LiteralPath $publishedAssembly, $testedAssembly
            $env:HS_TRAY_REPAIR = 'force-dependencies'
            $env:HS_TEST_REPAIR = 'force-dependencies'
            $trayRepair = Start-Command 'Tray repair' $nmake '/nologo /f build.mak HS_SKIP_NATIVE_DEPS=1 managed'
            $commands.Add($trayRepair)
            if ((Wait-Command $trayRepair) -ne 0) {
                $failed = $true
            } else {
                $publishedHash = Get-FileDigest $publishedAssembly
                $testedHash = Get-FileDigest $testedAssembly
                if ($publishedHash -ne $testedHash) {
                    [Console]::Error.WriteLine('The tray test assembly still differs from the published app; refusing to run stale tests.')
                    $failed = $true
                }
            }
        }
        if (-not $failed) {
            $trayTests = Start-Command 'Tray tests' (Join-Path $testOutput 'HotspotTray.Tests.exe') ''
            $commands.Add($trayTests)
        }
    }
    foreach ($command in @($nativeTests, $trayTests) | Where-Object { $null -ne $_ }) {
        if ((Wait-Command $command) -ne 0) { $failed = $true }
    }
    if ($failed) { exit 1 }
} finally {
    foreach ($command in $commands) {
        if (-not $command.Process.HasExited) { $command.Process.WaitForExit() }
        $command.Process.Dispose()
    }
}
Write-Output "Build OK: $env:HOTSPOT_BIN\hotspotd.exe, $env:HOTSPOT_BIN\HotspotTray.exe"
