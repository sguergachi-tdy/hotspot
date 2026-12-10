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

$repoUrl = 'https://github.com/sguergachi-tdy/hotspot'

<#
.SYNOPSIS
Stops packaging unless this checkout is exactly the published GitHub main, so every installed Hotspot is reproducible
from main. There is deliberately no switch or environment variable to skip this check.
.OUTPUTS
The full commit hash being packaged.
#>
function Assert-PublishedMain {
    $howToFix = 'Commit every change, push it to main on GitHub, then package from a clean checkout of main.'
    $origin = (git config --get remote.origin.url) -replace '\.git$', ''
    if ($LASTEXITCODE -ne 0 -or $origin -ne $repoUrl) {
        throw "Packaging refused: the origin remote is '$origin', not $repoUrl. $howToFix"
    }
    $changes = git status --porcelain --untracked-files=all
    if ($LASTEXITCODE -ne 0) { throw "Packaging refused: git status failed. $howToFix" }
    if ($changes) {
        throw "Packaging refused: the working tree has uncommitted or untracked files:`n$($changes -join "`n")`n$howToFix"
    }
    git fetch --quiet origin main
    if ($LASTEXITCODE -ne 0) { throw "Packaging refused: could not fetch main from $repoUrl to confirm this is the published commit. Check the network and try again." }
    $head = (git rev-parse HEAD).Trim()
    $main = (git rev-parse refs/remotes/origin/main).Trim()
    if ($head -ne $main) {
        git merge-base --is-ancestor $head $main
        $behind = $LASTEXITCODE -eq 0
        git merge-base --is-ancestor $main $head
        $ahead = $LASTEXITCODE -eq 0
        $state = if ($behind) { 'is behind GitHub main' }
            elseif ($ahead) { 'has commits that are not pushed to GitHub main' }
            else { 'is not on GitHub main' }
        throw "Packaging refused: this checkout ($head) $state ($main). $howToFix"
    }
    return $head
}

$commit = Assert-PublishedMain

if ($CopyToDesktop) {
    $desktop = [Environment]::GetFolderPath([Environment+SpecialFolder]::DesktopDirectory)
    if (-not $desktop -or -not (Test-Path -LiteralPath $desktop -PathType Container)) {
        throw 'Cannot find the current user''s Desktop.'
    }
}

# Never publish over the running app or include stale files from an earlier package.
$staging = Join-Path $PSScriptRoot 'obj\installer-build'
$payload = Join-Path $PSScriptRoot 'obj\installer-publish'
$releases = Join-Path $PSScriptRoot 'Releases'
if ($Publish) {
    # Only GitHub's releases feed the update base; the commit is already confirmed as published main.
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

    if (Test-Path -LiteralPath $payload) { Remove-Item -LiteralPath $payload -Recurse -Force }
    & dotnet publish tray\HotspotTray.csproj -c Release -p:Platform=x64 -p:Version=$Version `
        -r win-x64 --self-contained true -o $payload --nologo -v quiet
    if ($LASTEXITCODE -ne 0) { throw 'Self-contained tray publish failed.' }
    Copy-Item -LiteralPath (Join-Path $staging 'hotspotd.exe') -Destination $payload

    & dotnet tool run vpk -- pack --skip-updates --yes --packId Hotspot.Desktop --packTitle Hotspot --packAuthors Hotspot `
        --packVersion $Version --packDir $payload --mainExe HotspotTray.exe --runtime win-x64 `
        --icon (Join-Path $PSScriptRoot 'assets\hotspot.ico') --outputDir $releases
    if ($LASTEXITCODE -ne 0) { throw 'Velopack installer packaging failed.' }

    $installer = Join-Path $releases 'Hotspot.Desktop-win-Setup.exe'
    if (-not (Test-Path -LiteralPath $installer)) { throw "Installer not found: $installer" }
    & (Join-Path $PSScriptRoot 'tests\installer-smoke.ps1') `
        -Package (Join-Path $releases "Hotspot.Desktop-$Version-full.nupkg") -Payload $payload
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
