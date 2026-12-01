param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$')]
    [string] $Version,
    [switch] $CopyToDesktop,
    # Uploads the package to GitHub releases, where installed copies look for updates.
    [switch] $Publish
)

$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

if ($CopyToDesktop) {
    $desktop = [Environment]::GetFolderPath([Environment+SpecialFolder]::DesktopDirectory)
    if (-not $desktop -or -not (Test-Path -LiteralPath $desktop -PathType Container)) {
        throw 'Cannot find the current user''s Desktop.'
    }
}

# Never publish over the running app or include stale files from an earlier package.
$staging = Join-Path $PSScriptRoot 'obj\installer-build'
$publish = Join-Path $PSScriptRoot 'obj\installer-publish'
$releases = Join-Path $PSScriptRoot 'Releases'
$repoUrl = 'https://github.com/sguergachi-tdy/hotspot'
if ($Publish) {
    # A published release must be reproducible from a pushed commit, and only GitHub's releases feed its update base.
    if (git status --porcelain --untracked-files=no) { throw 'Commit your changes before publishing.' }
    $commit = (git rev-parse HEAD).Trim()
    if (-not (git branch -r --contains $commit)) { throw 'Push this commit before publishing.' }
    $token = (gh auth token).Trim()
    if (-not $token) { throw 'Sign in with `gh auth login` before publishing.' }
    $releases = Join-Path $PSScriptRoot 'obj\github-releases'
    if (Test-Path -LiteralPath $releases) { Remove-Item -LiteralPath $releases -Recurse -Force }
}
$previousOutput = $env:HOTSPOT_BIN
try {
    $env:HOTSPOT_BIN = $staging
    & .\build.cmd
    if ($LASTEXITCODE -ne 0) { throw 'Build or tests failed; installer was not packaged.' }

    & dotnet tool restore
    if ($LASTEXITCODE -ne 0) { throw 'Unable to restore the pinned Velopack packaging tool.' }
    if ($Publish) {
        # The latest release is the base for a small update package; the first release has none.
        & dotnet tool run vpk -- download github --repoUrl $repoUrl --token $token --outputDir $releases
        if ($LASTEXITCODE -ne 0) { Write-Warning 'No earlier GitHub release downloaded; publishing a full package only.' }
    }

    if (Test-Path -LiteralPath $publish) { Remove-Item -LiteralPath $publish -Recurse -Force }
    & dotnet publish tray\HotspotTray.csproj -c Release -p:Platform=x64 -p:Version=$Version `
        -r win-x64 --self-contained true -o $publish --nologo -v quiet
    if ($LASTEXITCODE -ne 0) { throw 'Self-contained tray publish failed.' }
    Copy-Item -LiteralPath (Join-Path $staging 'hotspotd.exe') -Destination $publish

    & dotnet tool run vpk -- pack --skip-updates --yes --packId Hotspot.Desktop --packTitle Hotspot --packAuthors Hotspot `
        --packVersion $Version --packDir $publish --mainExe HotspotTray.exe --runtime win-x64 `
        --icon (Join-Path $PSScriptRoot 'assets\hotspot.ico') --outputDir $releases
    if ($LASTEXITCODE -ne 0) { throw 'Velopack installer packaging failed.' }

    $installer = Join-Path $releases 'Hotspot.Desktop-win-Setup.exe'
    if (-not (Test-Path -LiteralPath $installer)) { throw "Installer not found: $installer" }
    & (Join-Path $PSScriptRoot 'tests\installer-smoke.ps1') `
        -Package (Join-Path $releases "Hotspot.Desktop-$Version-full.nupkg") -Payload $publish
    if ($Publish) {
        & dotnet tool run vpk -- upload github --repoUrl $repoUrl --token $token --outputDir $releases --publish `
            --tag "v$Version" --releaseName "Hotspot $Version" --targetCommitish $commit
        if ($LASTEXITCODE -ne 0) { throw 'GitHub release upload failed.' }
        Write-Output "Published: $repoUrl/releases/tag/v$Version"
    }
    if ($CopyToDesktop) {
        $destination = Join-Path $desktop 'Hotspot Setup.exe'
        $pending = Join-Path $desktop ([IO.Path]::GetRandomFileName())
        try {
            [IO.File]::Copy($installer, $pending)
            if ([IO.File]::Exists($destination)) {
                [IO.File]::Replace($pending, $destination, [NullString]::Value)
            } else {
                [IO.File]::Move($pending, $destination)
            }
        } finally {
            [IO.File]::Delete($pending)
        }
        Write-Output "Desktop installer ready: $destination"
    }
    Write-Output "Installer ready: $installer"
} finally {
    $env:HOTSPOT_BIN = $previousOutput
}
