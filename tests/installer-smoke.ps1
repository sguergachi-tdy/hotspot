param(
    [Parameter(Mandatory = $true)] [string] $Package,
    [Parameter(Mandatory = $true)] [string] $Payload
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $Package).Path)
try {
    $required = @(
        'HotspotTray.exe', 'HotspotTray.dll', 'HotspotTray.runtimeconfig.json', 'hotspotd.exe',
        'coreclr.dll', 'hostfxr.dll', 'System.Windows.Forms.dll', 'Velopack.dll', 'GitHub.Copilot.SDK.dll',
        'runtimes/win-x64/native/copilot.exe', 'runtimes/win-x64/native/copilot-runtime.exe')
    foreach ($name in $required) {
        if (-not $archive.GetEntry("lib/app/$name")) { throw "Required installer file missing: $name" }
    }
    if ($archive.Entries.FullName -match '(^|/)(hotspot_tests[^/]*|HotspotTray\.Tests[^/]*|\.build)(/|$)|\.pdb$') {
        throw 'Installer contains test binaries, build metadata or debug symbols.'
    }
    $manifestReader = [IO.StreamReader]::new($archive.GetEntry('Hotspot.Desktop.nuspec').Open())
    try { [xml] $manifest = $manifestReader.ReadToEnd() } finally { $manifestReader.Dispose() }
    if ($manifest.package.metadata.id -ne 'Hotspot.Desktop') {
        throw 'Installation ID must stay separate from the Hotspot capture-data directory.'
    }
    $reader = [IO.StreamReader]::new($archive.GetEntry('lib/app/HotspotTray.runtimeconfig.json').Open())
    try { $runtime = $reader.ReadToEnd() | ConvertFrom-Json } finally { $reader.Dispose() }
    if ($runtime.runtimeOptions.framework -or $runtime.runtimeOptions.frameworks -or
        $runtime.runtimeOptions.includedFrameworks.name -notcontains 'Microsoft.WindowsDesktop.App') {
        throw 'Installer must bundle the Windows Desktop .NET runtime, not require a separate installation.'
    }
    foreach ($name in @('HotspotTray.dll', 'hotspotd.exe')) {
        $stream = $archive.GetEntry("lib/app/$name").Open()
        $sha = [Security.Cryptography.SHA256]::Create()
        try {
            $hash = [Convert]::ToBase64String($sha.ComputeHash($stream))
            $file = [IO.File]::OpenRead((Join-Path $Payload $name))
            try { $expected = [Convert]::ToBase64String($sha.ComputeHash($file)) }
            finally { $file.Dispose() }
            if ($hash -ne $expected) { throw "Packaged binary differs from published payload: $name" }
        } finally { $sha.Dispose(); $stream.Dispose() }
    }
} finally {
    $archive.Dispose()
}

# Real install hooks must exit before normal tray startup, even while the user's copy is running.
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$before = Get-ItemPropertyValue -LiteralPath $runKey -Name Hotspot -ErrorAction SilentlyContinue
foreach ($hook in @('--veloapp-install', '--veloapp-updated', '--veloapp-obsolete', '--veloapp-uninstall')) {
    $process = Start-Process -FilePath (Join-Path $Payload 'HotspotTray.exe') `
        -ArgumentList $hook, $manifest.package.metadata.version -PassThru
    try {
        if (-not $process.WaitForExit(10000)) {
            Stop-Process -Id $process.Id
            throw "Installer hook did not exit promptly: $hook"
        }
        if ($process.ExitCode -ne 0) { throw "Installer hook failed: $hook (exit $($process.ExitCode))" }
    } finally { $process.Dispose() }
}
$after = Get-ItemPropertyValue -LiteralPath $runKey -Name Hotspot -ErrorAction SilentlyContinue
if ($before -ne $after) { throw 'Packaging checks modified another installation''s sign-in registration.' }
Write-Output 'Installer smoke checks passed: self-contained payload, matching binaries and fast-exit lifecycle hooks.'
