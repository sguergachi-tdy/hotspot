# Generates assets\hotspot.ico (16-256 px, PNG-compressed frames) using only System.Drawing.
# Re-run after changing the design: powershell -File tools\make-icon.ps1
Add-Type -AssemblyName System.Drawing
$ErrorActionPreference = 'Stop'

$sizes = 16, 20, 24, 32, 40, 48, 64, 256
$assets = Join-Path $PSScriptRoot '..\assets'
New-Item -ItemType Directory -Force $assets | Out-Null
$out = Join-Path (Resolve-Path $assets).Path 'hotspot.ico'

# Draws one frame: dark rounded tile with an amber/orange/red "heat" target.
function New-Frame([int]$size) {
    $bmp = New-Object Drawing.Bitmap $size, $size, ([Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'HighQuality'

    $d = [Math]::Max(4.0, $size * 0.44)
    $e = $size - 1 - $d
    $path = New-Object Drawing.Drawing2D.GraphicsPath
    $path.AddArc(0, 0, $d, $d, 180, 90); $path.AddArc($e, 0, $d, $d, 270, 90)
    $path.AddArc($e, $e, $d, $d, 0, 90); $path.AddArc(0, $e, $d, $d, 90, 90); $path.CloseFigure()
    $tile = New-Object Drawing.Drawing2D.LinearGradientBrush ([Drawing.Point]::new(0, 0)), ([Drawing.Point]::new(0, $size)), ([Drawing.Color]::FromArgb(0x2B, 0x2F, 0x36)), ([Drawing.Color]::FromArgb(0x15, 0x17, 0x1B))
    $g.FillPath($tile, $path)

    $c = ($size - 1) / 2.0
    $rings = @(
        @{ R = 0.36; W = 0.08; Color = [Drawing.Color]::FromArgb(0xFF, 0xC1, 0x07) },
        @{ R = 0.22; W = 0.09; Color = [Drawing.Color]::FromArgb(0xFF, 0x7A, 0x1A) }
    )
    foreach ($ring in $rings) {
        if ($size -lt 20 -and $ring.R -lt 0.3) { continue }  # 16 px: one ring + core stays legible
        $r = $size * $ring.R
        $pen = New-Object Drawing.Pen $ring.Color, ([Math]::Max(1.5, $size * $ring.W))
        $g.DrawEllipse($pen, $c - $r, $c - $r, 2 * $r, 2 * $r); $pen.Dispose()
    }
    $core = $size * 0.11
    $hot = New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(0xFF, 0x3B, 0x30))
    $g.FillEllipse($hot, $c - $core, $c - $core, 2 * $core, 2 * $core)
    $g.Dispose()
    return $bmp
}

$frames = foreach ($s in $sizes) {
    $bmp = New-Frame $s
    $ms = New-Object IO.MemoryStream
    $bmp.Save($ms, [Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
    , $ms.ToArray()
}

# ICO container: ICONDIR, one ICONDIRENTRY per frame, then the PNG payloads.
$file = New-Object IO.MemoryStream
$w = New-Object IO.BinaryWriter $file
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $dim = if ($sizes[$i] -ge 256) { 0 } else { $sizes[$i] }
    $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32)
    $w.Write([uint32]$frames[$i].Length); $w.Write([uint32]$offset)
    $offset += $frames[$i].Length
}
foreach ($f in $frames) { $w.Write($f) }
$w.Flush()
[IO.File]::WriteAllBytes($out, $file.ToArray())
Write-Output "wrote $out ($($file.Length) bytes)"
