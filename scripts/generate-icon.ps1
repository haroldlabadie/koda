Add-Type -AssemblyName System.Drawing
$ErrorActionPreference = 'Stop'

function New-RoundedRectPath([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2.0
    $path.AddArc($x, $y, $d, $d, 180, 90)
    $path.AddArc(($x + $w - $d), $y, $d, $d, 270, 90)
    $path.AddArc(($x + $w - $d), ($y + $h - $d), $d, $d, 0, 90)
    $path.AddArc($x, ($y + $h - $d), $d, $d, 90, 90)
    $path.CloseFigure()
    return $path
}

function Render-KodaIcon([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.Clear([System.Drawing.Color]::Transparent)

    [float]$s = [float]$size / 256.0

    # Matte warm charcoal squircle chassis
    [float]$pad = 12.0 * $s
    [float]$w = [float]$size - (2.0 * $pad)
    [float]$rad = 56.0 * $s
    $outerPath = New-RoundedRectPath $pad $pad $w $w $rad

    $p1 = New-Object System.Drawing.PointF($pad, $pad)
    $p2 = New-Object System.Drawing.PointF(($pad + $w), ($pad + $w))
    $bgBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        $p1, $p2,
        [System.Drawing.Color]::FromArgb(255, 0x26, 0x2A, 0x33),
        [System.Drawing.Color]::FromArgb(255, 0x11, 0x13, 0x17)
    )
    $g.FillPath($bgBrush, $outerPath)

    # Subtle machined bevel edge
    [float]$rimWidth = [Math]::Max(1.0, 3.0 * $s)
    $rimPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(255, 0x3E, 0x45, 0x52), $rimWidth)
    $g.DrawPath($rimPen, $outerPath)

    # Recessed G9N9N D-pad acoustic dial
    [float]$cx = [float]$size / 2.0
    [float]$cy = [float]$size / 2.0
    [float]$ringR = 72.0 * $s
    $dishRect = New-Object System.Drawing.RectangleF(($cx - $ringR), ($cy - $ringR), ($ringR * 2.0), ($ringR * 2.0))
    $dp1 = New-Object System.Drawing.PointF(($cx - $ringR), ($cy - $ringR))
    $dp2 = New-Object System.Drawing.PointF(($cx + $ringR), ($cy + $ringR))
    $dishBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        $dp1, $dp2,
        [System.Drawing.Color]::FromArgb(255, 0x12, 0x14, 0x18),
        [System.Drawing.Color]::FromArgb(255, 0x1E, 0x22, 0x2A)
    )
    $g.FillEllipse($dishBrush, $dishRect)

    [float]$ringWidth = [Math]::Max(1.0, 3.4 * $s)
    $ringPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(255, 0x4E, 0x56, 0x66), $ringWidth)
    $g.DrawEllipse($ringPen, $dishRect)

    # Subtle 4-way tactile index dots on outer ring
    if ($size -ge 32) {
        $tickBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(190, 0x94, 0x9C, 0xAA))
        [float]$tickR = [Math]::Max(1.4, 4.2 * $s)
        [float]$tickDist = 54.0 * $s
        $coords = @(
            @($cx, ($cy - $tickDist)),
            @($cx, ($cy + $tickDist)),
            @(($cx - $tickDist), $cy),
            @(($cx + $tickDist), $cy)
        )
        foreach ($pt in $coords) {
            [float]$tx = $pt[0] - $tickR
            [float]$ty = $pt[1] - $tickR
            $g.FillEllipse($tickBrush, $tx, $ty, ($tickR * 2.0), ($tickR * 2.0))
        }
        $tickBrush.Dispose()
    }

    # Signature Braun Vermilion center record button
    [float]$coreR = if ($size -le 24) { 38.0 * $s } else { 33.0 * $s }
    $coreRect = New-Object System.Drawing.RectangleF(($cx - $coreR), ($cy - $coreR), ($coreR * 2.0), ($coreR * 2.0))
    $cp1 = New-Object System.Drawing.PointF(($cx - $coreR), ($cy - $coreR))
    $cp2 = New-Object System.Drawing.PointF(($cx + $coreR), ($cy + $coreR))
    $coreBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        $cp1, $cp2,
        [System.Drawing.Color]::FromArgb(255, 0xF3, 0x70, 0x53),
        [System.Drawing.Color]::FromArgb(255, 0xD8, 0x4A, 0x2E)
    )
    $g.FillEllipse($coreBrush, $coreRect)

    if ($size -ge 48) {
        [float]$hiInset = 3.0 * $s
        $hiPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(95, 255, 255, 255), [Math]::Max(1.0, 2.2 * $s))
        $g.DrawArc(
            $hiPen,
            ($cx - $coreR + $hiInset),
            ($cy - $coreR + $hiInset),
            (($coreR - $hiInset) * 2.0),
            (($coreR - $hiInset) * 2.0),
            205.0,
            110.0
        )
        $hiPen.Dispose()
    }

    $coreBrush.Dispose()
    $ringPen.Dispose()
    $dishBrush.Dispose()
    $rimPen.Dispose()
    $bgBrush.Dispose()
    $outerPath.Dispose()
    $g.Dispose()
    return $bmp
}

$assetsDir = Join-Path $PSScriptRoot '..\src\Koda.App\Assets'
New-Item -ItemType Directory -Force -Path $assetsDir | Out-Null

$sizes = @(16, 20, 24, 32, 48, 64, 128, 256)
$pngBytesList = New-Object System.Collections.Generic.List[byte[]]

foreach ($sz in $sizes) {
    $bmp = Render-KodaIcon $sz
    if ($sz -eq 256) {
        $bmp.Save((Join-Path $assetsDir 'koda-256.png'), [System.Drawing.Imaging.ImageFormat]::Png)
    }
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $pngBytesList.Add($ms.ToArray())
    $ms.Dispose()
    $bmp.Dispose()
}

$icoPath = Join-Path $assetsDir 'koda.ico'
$fs = [System.IO.File]::Create($icoPath)
$bw = New-Object System.IO.BinaryWriter($fs)
$bw.Write([UInt16]0)
$bw.Write([UInt16]1)
$bw.Write([UInt16]$sizes.Count)

[UInt32]$offset = 6 + (16 * $sizes.Count)
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $sz = $sizes[$i]
    [byte]$dim = 0
    if ($sz -lt 256) { $dim = [byte]$sz }
    $bytes = $pngBytesList[$i]
    $bw.Write($dim)
    $bw.Write($dim)
    $bw.Write([byte]0)
    $bw.Write([byte]0)
    $bw.Write([UInt16]1)
    $bw.Write([UInt16]32)
    $bw.Write([UInt32]$bytes.Length)
    $bw.Write([UInt32]$offset)
    $offset += [UInt32]$bytes.Length
}
foreach ($bytes in $pngBytesList) {
    $bw.Write($bytes)
}
$bw.Dispose()
$fs.Dispose()

Write-Host "Generated $icoPath ($((Get-Item $icoPath).Length) bytes)"
