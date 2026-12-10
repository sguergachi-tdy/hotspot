# Proves package.ps1 refuses to package anything except a clean checkout of the published GitHub main.
# Uses throwaway local repositories; GitHub is never contacted because the test clone redirects the GitHub URL locally.
$ErrorActionPreference = 'Stop'
$source = Split-Path $PSScriptRoot -Parent
$gitHubUrl = 'https://github.com/sguergachi-tdy/hotspot.git'
$root = Join-Path ([IO.Path]::GetTempPath()) ('hotspot-package-guard-' + [Guid]::NewGuid().ToString('N'))
$failures = 0

<# Runs git in a test repository and stops the test if git fails. #>
function Invoke-Git([string] $repo, [string[]] $arguments) {
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try { $text = & git -C $repo @arguments 2>&1 | Out-String } finally { $ErrorActionPreference = $previous }
    if ($LASTEXITCODE -ne 0) { throw "git $($arguments -join ' ') failed in $repo`n$text" }
}

<# Creates a clone whose origin is the real GitHub URL but whose fetches and pushes go to a local bare repository. #>
function New-Clone([string] $name, [string] $bare) {
    $repo = Join-Path $root $name
    Invoke-Git $root @('init', '--quiet', '-b', 'main', $repo)
    Invoke-Git $repo @('config', 'user.name', 'Package guard test')
    Invoke-Git $repo @('config', 'user.email', 'package-guard@example.invalid')
    Invoke-Git $repo @('config', 'core.autocrlf', 'false')
    Invoke-Git $repo @('config', "url.$bare.insteadOf", $gitHubUrl)
    Invoke-Git $repo @('remote', 'add', 'origin', $gitHubUrl)
    return $repo
}

<# Runs the copied package script and returns its exit code and combined output. #>
function Invoke-Package([string] $repo) {
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $text = & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $repo 'package.ps1') -Version 1.0.0 2>&1 | Out-String
    } finally { $ErrorActionPreference = $previous }
    return [PSCustomObject]@{ Code = $LASTEXITCODE; Text = $text }
}

<# Records one expected refusal, including the reason shown to the user. #>
function Assert-Refused([string] $case, [string] $repo, [string] $reason) {
    $result = Invoke-Package $repo
    if ($result.Code -ne 0 -and $result.Text -match 'Packaging refused' -and $result.Text -match [regex]::Escape($reason)) {
        Write-Output "PASS: $case"
    } else {
        Write-Output "FAIL: $case (exit $($result.Code))`n$($result.Text)"
        $script:failures++
    }
}

try {
    New-Item -ItemType Directory -Path $root | Out-Null
    $bare = Join-Path $root 'origin.git'
    Invoke-Git $root @('init', '--quiet', '--bare', '-b', 'main', $bare)
    $work = New-Clone 'work' $bare
    Copy-Item -LiteralPath (Join-Path $source 'package.ps1') -Destination $work
    Invoke-Git $work @('add', 'package.ps1')
    Invoke-Git $work @('commit', '--quiet', '-m', 'Published main')
    Invoke-Git $work @('push', '--quiet', 'origin', 'main')

    $published = Invoke-Package $work
    if ($published.Text -notmatch 'Packaging refused' -and $published.Text -match 'build\.cmd') {
        Write-Output 'PASS: a clean checkout of published main passes the guard and reaches the build'
    } else {
        Write-Output "FAIL: published main was not allowed through the guard`n$($published.Text)"
        $failures++
    }

    Set-Content -LiteralPath (Join-Path $work 'untracked.txt') -Value 'not committed'
    Assert-Refused 'an untracked file' $work 'untracked.txt'
    Remove-Item -LiteralPath (Join-Path $work 'untracked.txt')
    Add-Content -LiteralPath (Join-Path $work 'package.ps1') -Value '# local edit'
    Assert-Refused 'an uncommitted edit' $work 'uncommitted or untracked'
    Invoke-Git $work @('checkout', '--quiet', '--', 'package.ps1')

    Invoke-Git $work @('checkout', '--quiet', '-b', 'feature')
    Set-Content -LiteralPath (Join-Path $work 'feature.txt') -Value 'feature'
    Invoke-Git $work @('add', 'feature.txt')
    Invoke-Git $work @('commit', '--quiet', '-m', 'Feature only')
    Assert-Refused 'a commit not pushed to main' $work 'not pushed to GitHub main'
    Invoke-Git $work @('checkout', '--quiet', 'main')

    $other = New-Clone 'other' $bare
    Invoke-Git $other @('pull', '--quiet', 'origin', 'main')
    Set-Content -LiteralPath (Join-Path $other 'newer.txt') -Value 'newer'
    Invoke-Git $other @('add', 'newer.txt')
    Invoke-Git $other @('commit', '--quiet', '-m', 'Newer main')
    Invoke-Git $other @('push', '--quiet', 'origin', 'main')
    Assert-Refused 'a main that is behind GitHub' $work 'is behind GitHub main'

    Invoke-Git $work @('checkout', '--quiet', 'feature')
    Assert-Refused 'a branch that diverged from main' $work 'is not on GitHub main'
    Invoke-Git $work @('checkout', '--quiet', 'main')

    Invoke-Git $work @('remote', 'set-url', 'origin', 'https://github.com/someone-else/hotspot.git')
    Assert-Refused 'an origin other than the Hotspot GitHub repository' $work 'someone-else'
} finally {
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}

if ($failures -gt 0) { Write-Output "$failures package guard check(s) failed."; exit 1 }
Write-Output 'All package guard checks passed.'
