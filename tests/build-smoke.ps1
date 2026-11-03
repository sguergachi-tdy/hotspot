param([switch] $CheckFailure, [switch] $ToolchainReady)

$ErrorActionPreference = 'Stop'
Set-Location (Split-Path $PSScriptRoot -Parent)
if (-not $env:HOTSPOT_BIN) { throw 'Set HOTSPOT_BIN to a separate, successfully built output directory.' }
$output = [IO.Path]::GetFullPath($env:HOTSPOT_BIN).TrimEnd('\')
$liveOutput = [IO.Path]::GetFullPath('bin').TrimEnd('\')
if ($output -eq $liveOutput -or -not (Test-Path -LiteralPath $output)) {
    throw 'Build smoke checks require a separate, existing output directory.'
}

# Set up the same toolchain as build.cmd once, instead of repeating it for every probe.
if (-not $ToolchainReady) {
    $command = 'call "' + [IO.Path]::GetFullPath('setup-msvc.cmd') +
        '" && powershell.exe -NoProfile -ExecutionPolicy Bypass -File "' + $PSCommandPath + '" -ToolchainReady'
    if ($CheckFailure) { $command += ' -CheckFailure' }
    & $env:ComSpec /d /c $command
    exit $LASTEXITCODE
}

# Capture native stderr without PowerShell treating an expected nonzero exit as a terminating error.
function Invoke-Build([string] $arguments) {
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $parameters = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', 'build.ps1')
        if ($arguments) { $parameters += $arguments }
        $lines = & powershell.exe @parameters 2>&1
        $code = $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $previous
    }
    return [PSCustomObject]@{ Code = $code; Text = ($lines | Out-String) }
}

function Get-BuildPlan {
    $result = Invoke-Build '-DryRun'
    if ($result.Code -ne 0) { throw "Build planning failed:`n$($result.Text)" }
    return $result.Text
}

function Assert([bool] $condition, [string] $message) {
    if (-not $condition) { throw $message }
}

# Restore each timestamp even if the build plan or assertion fails.
function With-NewerFile([string] $path, [scriptblock] $check) {
    $file = (Resolve-Path -LiteralPath $path).Path
    $original = [IO.File]::GetLastWriteTimeUtc($file)
    $newTime = [DateTime]::UtcNow.AddMinutes(1)
    if ($original -ge $newTime) { $newTime = $original.AddSeconds(1) }
    try {
        [IO.File]::SetLastWriteTimeUtc($file, $newTime)
        & $check
    } finally {
        [IO.File]::SetLastWriteTimeUtc($file, $original)
    }
}

# Temporarily hide a generated file without overwriting an existing backup.
function With-MissingFile([string] $path, [scriptblock] $check) {
    $file = (Resolve-Path -LiteralPath $path).Path
    $backup = [IO.Path]::GetFullPath('obj\hotspot-smoke-backup')
    if ($backup.StartsWith($output + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw 'The smoke backup must be outside the published output directory.'
    }
    if (Test-Path -LiteralPath $backup) { throw "Backup already exists: $backup" }
    Move-Item -LiteralPath $file -Destination $backup
    try {
        & $check
    } finally {
        if (Test-Path -LiteralPath $file) { throw "Cannot restore $backup because $file was recreated." }
        Move-Item -LiteralPath $backup -Destination $file
    }
}

function NativeSources([string] $plan) {
    $compile = ($plan -split "`r?`n" | Where-Object { $_ -match '^\s*cl\s.*\s/c\s' }) -join "`n"
    return @([regex]::Matches($compile, '(?i)\bservice\\([a-z0-9_]+\.cpp)\b') |
        ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique)
}

$completed = $false
try {
    $plan = Get-BuildPlan
    Assert ($plan -notmatch '(?im)^\s*(cl|rc|dotnet)\s') 'Run a successful build before the smoke checks.'

    With-NewerFile 'service\sampler.cpp' {
        $plan = Get-BuildPlan
        Assert ((NativeSources $plan) -join ',' -eq 'sampler.cpp') 'A source change must compile only that source.'
        Assert ($plan -notmatch 'tests\\tests\.cpp') 'A service-only change must reuse the native test object.'
        Assert ($plan -match 'hotspotd\.exe' -and $plan -match 'hotspot_tests\.exe') 'A service change must relink both executables.'
        Assert ($plan -notmatch '(?im)^\s*dotnet\s') 'A service-only change must not rebuild the tray.'
    }

    With-NewerFile 'service\model.h' {
        $plan = Get-BuildPlan
        $header = [IO.Path]::GetFullPath('service\model.h')
        $expected = @(Get-ChildItem service -Filter '*.cpp' -File | ForEach-Object {
            $report = Get-Content -Raw -LiteralPath (Join-Path 'obj\dependencies' ($_.Name + '.json')) | ConvertFrom-Json
            if ($report.Data.Includes -contains $header) { $_.Name }
        } | Sort-Object -Unique)
        Assert (((NativeSources $plan) -join ',') -eq ($expected -join ',')) 'A header change must compile exactly its recorded dependents.'
        $testReport = Get-Content -Raw -LiteralPath 'obj\dependencies\tests.cpp.json' | ConvertFrom-Json
        $testDepends = $testReport.Data.Includes -contains $header
        Assert (($plan -match 'tests\\tests\.cpp') -eq $testDepends) 'The native test object must follow its recorded headers.'
    }

    With-NewerFile 'tests\tray\TrayTests.cs' {
        $plan = Get-BuildPlan
        Assert ($plan -match 'dotnet build tests\\tray\\HotspotTray\.Tests\.csproj' -and
            $plan -notmatch 'dotnet publish' -and (NativeSources $plan).Count -eq 0) 'A tray test change must rebuild only the tray tests.'
    }
    With-NewerFile 'tray\Program.cs' {
        $plan = Get-BuildPlan
        Assert ($plan -match 'dotnet publish' -and $plan -match 'dotnet build tests\\tray\\HotspotTray\.Tests\.csproj' -and
            (NativeSources $plan).Count -eq 0) 'A tray change must rebuild the app and its tests, not the collector.'
    }
    With-NewerFile 'assets\hotspot.ico' {
        $plan = Get-BuildPlan
        Assert ($plan -match 'dotnet publish' -and $plan -match 'dotnet build tests\\tray\\HotspotTray\.Tests\.csproj') 'An icon change must rebuild the tray and its tests.'
    }
    With-MissingFile (Join-Path $output 'HotspotTray.runtimeconfig.json') {
        Assert ((Get-BuildPlan) -match 'dotnet publish') 'A missing published file must trigger a publish.'
    }
    With-MissingFile (Join-Path $output 'runtimes\win-x64\native\copilot-runtime.exe') {
        Assert ((Get-BuildPlan) -match 'dotnet publish') 'A missing Copilot runtime asset must trigger a publish.'
    }
    With-MissingFile (Join-Path $output '.build\published-assets.json') {
        $manifest = Join-Path $output '.build\published-assets.json'
        try {
            [IO.File]::WriteAllText($manifest, '["HotspotTray.exe",')
            Assert ((Get-BuildPlan) -match 'dotnet publish') 'A malformed publish manifest must trigger a publish.'
        } finally {
            if (Test-Path -LiteralPath $manifest) { Remove-Item -LiteralPath $manifest }
        }
    }
    With-MissingFile 'tests\tray\bin\x64\Release\net9.0-windows\HotspotTray.Tests.runtimeconfig.json' {
        Assert ((Get-BuildPlan) -match 'dotnet build tests\\tray\\HotspotTray\.Tests\.csproj') 'A missing test output must trigger a test build.'
    }
    With-MissingFile 'obj\tray-test-assets.json' {
        $manifest = [IO.Path]::GetFullPath('obj\tray-test-assets.json')
        try {
            [IO.File]::WriteAllText($manifest, '{"files":[]}')
            Assert ((Get-BuildPlan) -match 'dotnet build tests\\tray\\HotspotTray\.Tests\.csproj') 'An invalid test manifest must trigger a test build.'
        } finally {
            if (Test-Path -LiteralPath $manifest) { Remove-Item -LiteralPath $manifest }
        }
    }
    With-MissingFile 'obj\dotnet-revision.txt' {
        $marker = [IO.Path]::GetFullPath('obj\dotnet-revision.txt')
        try {
            [IO.File]::WriteAllText($marker, 'outdated revision')
            $plan = Get-BuildPlan
            Assert ($plan -match 'dotnet publish' -and $plan -match 'dotnet build tests\\tray\\HotspotTray\.Tests\.csproj') `
                'A changed Git revision must rebuild the tray and its tests.'
        } finally {
            if (Test-Path -LiteralPath $marker) { Remove-Item -LiteralPath $marker }
        }
    }
    With-MissingFile 'obj\dependencies\sampler.cpp.json' {
        Assert (((NativeSources (Get-BuildPlan)) -join ',') -eq 'sampler.cpp') 'A missing dependency report must force its source to rebuild.'
    }
    With-MissingFile 'obj\dependencies\sampler.cpp.json' {
        $report = [IO.Path]::GetFullPath('obj\dependencies\sampler.cpp.json')
        try {
            $invalid = @{ Data = @{ Source = [IO.Path]::GetFullPath('service\sampler.cpp'); Includes = $null } } |
                ConvertTo-Json -Compress
            [IO.File]::WriteAllText($report, $invalid)
            Assert (((NativeSources (Get-BuildPlan)) -join ',') -eq 'sampler.cpp') 'An invalid dependency report must force its source to rebuild.'
        } finally {
            if (Test-Path -LiteralPath $report) { Remove-Item -LiteralPath $report }
        }
    }

    if ($CheckFailure) {
        $testExe = Join-Path $output 'hotspot_tests.exe'
        With-MissingFile $testExe {
            try {
                Copy-Item -LiteralPath (Join-Path $env:SystemRoot 'System32\where.exe') -Destination $testExe
                [IO.File]::SetLastWriteTimeUtc($testExe, [DateTime]::UtcNow.AddMinutes(1))
                $result = Invoke-Build ''
                Assert ($result.Code -ne 0 -and $result.Text -match '\d+ tray checks passed') `
                    "A failing native suite must fail the build while the tray suite still runs.`n$($result.Text)"
            } finally {
                if (Test-Path -LiteralPath $testExe) { Remove-Item -LiteralPath $testExe }
            }
        }

        $publishedApp = Join-Path $output 'HotspotTray.dll'
        $testedApp = [IO.Path]::GetFullPath('tests\tray\bin\x64\Release\net9.0-windows\HotspotTray.dll')
        foreach ($staleApp in @($publishedApp, $testedApp)) {
            With-MissingFile $staleApp {
                try {
                    Copy-Item -LiteralPath 'tests\tray\bin\x64\Release\net9.0-windows\HotspotTray.Tests.dll' -Destination $staleApp
                    $result = Invoke-Build ''
                    $published = [Convert]::ToBase64String([IO.File]::ReadAllBytes($publishedApp))
                    $tested = [Convert]::ToBase64String([IO.File]::ReadAllBytes($testedApp))
                    Assert ($result.Code -eq 0 -and $result.Text -match 'Tray repair' -and
                        $result.Text -match '\d+ tray checks passed' -and $published -eq $tested) `
                        "Mismatched tray tests must be rebuilt before they run.`n$($result.Text)"
                } finally {
                    if (Test-Path -LiteralPath $staleApp) { Remove-Item -LiteralPath $staleApp }
                }
            }
        }
    }
    $completed = $true
} finally {
    # Restore the generated dependency rules after the missing-report check.
    $plan = Get-BuildPlan
    if ($completed) {
        Assert ($plan -notmatch '(?im)^\s*(cl|rc|dotnet)\s') 'Restored outputs must leave the build up to date.'
    }
}
Write-Output 'Build dependency and output-repair checks passed.'
