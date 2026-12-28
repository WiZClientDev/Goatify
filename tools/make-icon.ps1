Add-Type -AssemblyName System.Drawing

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$assets = Join-Path $root "src\Luma\Assets"
New-Item -ItemType Directory -Force -Path $assets | Out-Null

function New-RoundedPath([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    $path.AddArc($x, $y, $d, $d, 180, 90)
    $path.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $path.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $path.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $path.CloseFigure()
    return $path
}

function New-LumaBitmap([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)

    $s = $size / 256.0
    $pad = 6.0 * $s
    $radius = 56.0 * $s
    $rect = New-Object System.Drawing.RectangleF $pad, $pad, ($size - 2 * $pad), ($size - 2 * $pad)
    $shape = New-RoundedPath $rect.X $rect.Y $rect.Width $rect.Height $radius

    $start = New-Object System.Drawing.PointF ($size * 0.05), ($size * 0.05)
    $end = New-Object System.Drawing.PointF ($size * 0.95), ($size * 0.95)
    $c1 = [System.Drawing.Color]::FromArgb(255, 124, 58, 237)
    $c2 = [System.Drawing.Color]::FromArgb(255, 236, 72, 153)
    $grad = New-Object System.Drawing.Drawing2D.LinearGradientBrush $start, $end, $c1, $c2
    $g.FillPath($grad, $shape)

    # Soft top-left sheen
    $sheenStart = New-Object System.Drawing.PointF 0, 0
    $sheenEnd = New-Object System.Drawing.PointF 0, $size
    $sheen = New-Object System.Drawing.Drawing2D.LinearGradientBrush $sheenStart, $sheenEnd, ([System.Drawing.Color]::FromArgb(62, 255, 255, 255)), ([System.Drawing.Color]::FromArgb(0, 255, 255, 255))
    $g.SetClip($shape)
    $g.FillRectangle($sheen, 0, 0, $size, $size)
    $g.ResetClip()

    # Waveform bars
    $heights = @(62, 106, 148, 106, 62)
    $barWidth = 24.0
    $gap = 18.0
    $total = 5 * $barWidth + 4 * $gap
    $x0 = ($size - $total * $s) / 2.0
    $white = [System.Drawing.Color]::FromArgb(255, 255, 255, 255)
    $barBrush = New-Object System.Drawing.SolidBrush $white
    for ($i = 0; $i -lt 5; $i++) {
        $h = $heights[$i] * $s
        $x = $x0 + $i * ($barWidth + $gap) * $s
        $y = ($size - $h) / 2.0
        $bar = New-RoundedPath $x $y ($barWidth * $s) $h (12.0 * $s)
        $g.FillPath($barBrush, $bar)
        $bar.Dispose()
    }

    $barBrush.Dispose()
    $grad.Dispose()
    $sheen.Dispose()
    $shape.Dispose()
    $g.Dispose()
    return $bmp
}

$sizes = @(16, 24, 32, 48, 64, 128, 256)
$pngs = @()
$master = New-LumaBitmap 256
$master.Save((Join-Path $assets "luma.png"), [System.Drawing.Imaging.ImageFormat]::Png)
$master.Dispose()

foreach ($sz in $sizes) {
    $bmp = New-LumaBitmap $sz
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $pngs += ,@($sz, $ms.ToArray())
    $bmp.Dispose()
    $ms.Dispose()
}

$icoPath = Join-Path $assets "luma.ico"
$fs = [System.IO.File]::Create($icoPath)
$bw = New-Object System.IO.BinaryWriter $fs
$bw.Write([UInt16]0)
$bw.Write([UInt16]1)
$bw.Write([UInt16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
foreach ($entry in $pngs) {
    $sz = $entry[0]
    $data = $entry[1]
    $bw.Write([Byte]($(if ($sz -ge 256) { 0 } else { $sz })))
    $bw.Write([Byte]($(if ($sz -ge 256) { 0 } else { $sz })))
    $bw.Write([Byte]0)
    $bw.Write([Byte]0)
    $bw.Write([UInt16]1)
    $bw.Write([UInt16]32)
    $bw.Write([UInt32]$data.Length)
    $bw.Write([UInt32]$offset)
    $offset += $data.Length
}
foreach ($entry in $pngs) {
    $bw.Write($entry[1])
}
$bw.Flush()
$bw.Dispose()
$fs.Dispose()

Write-Output "Created $icoPath and luma.png"
