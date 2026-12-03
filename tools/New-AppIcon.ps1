<#
.SYNOPSIS
    Regenerates src/MediaPlayer/Assets/AppIcon.ico (multi-resolution, PNG-compressed frames).
.DESCRIPTION
    The icon is drawn from vector primitives so every frame is rendered natively at its
    size instead of being downscaled. Small frames (16-24 px) drop the lighting effects and
    use a larger play mark so they stay bold in the taskbar and title bar. Run from the
    repository root with PowerShell 7+.
#>
[CmdletBinding()]
param(
    [string]$OutputPath = (Join-Path $PSScriptRoot '..\src\MediaPlayer\Assets\AppIcon.ico')
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

function New-RoundedRectPath([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $path = [System.Drawing.Drawing2D.GraphicsPath]::new()
    $d = $r * 2
    $path.AddArc($x, $y, $d, $d, 180, 90)
    $path.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $path.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $path.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $path.CloseFigure()
    return $path
}

# Closed polygon whose corners are replaced by curves reaching $reach along each edge.
function New-RoundedPolygonPath([System.Drawing.PointF[]]$points, [float]$reach) {
    $path = [System.Drawing.Drawing2D.GraphicsPath]::new()
    $n = $points.Length
    for ($i = 0; $i -lt $n; $i++) {
        $prev = $points[($i - 1 + $n) % $n]; $cur = $points[$i]; $next = $points[($i + 1) % $n]
        $toPrev = [Math]::Sqrt([Math]::Pow($prev.X - $cur.X, 2) + [Math]::Pow($prev.Y - $cur.Y, 2))
        $toNext = [Math]::Sqrt([Math]::Pow($next.X - $cur.X, 2) + [Math]::Pow($next.Y - $cur.Y, 2))
        $r = [Math]::Min($reach, [Math]::Min($toPrev, $toNext) * 0.45)
        $a = [System.Drawing.PointF]::new($cur.X + ($prev.X - $cur.X) * $r / $toPrev, $cur.Y + ($prev.Y - $cur.Y) * $r / $toPrev)
        $b = [System.Drawing.PointF]::new($cur.X + ($next.X - $cur.X) * $r / $toNext, $cur.Y + ($next.Y - $cur.Y) * $r / $toNext)
        $c1 = [System.Drawing.PointF]::new($a.X + ($cur.X - $a.X) * 2 / 3, $a.Y + ($cur.Y - $a.Y) * 2 / 3)
        $c2 = [System.Drawing.PointF]::new($b.X + ($cur.X - $b.X) * 2 / 3, $b.Y + ($cur.Y - $b.Y) * 2 / 3)
        $path.AddBezier($a, $c1, $c2, $b)
    }
    $path.CloseFigure()
    return $path
}

function New-IconFrame([int]$size) {
    $bmp = [System.Drawing.Bitmap]::new($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)
    $small = $size -lt 32

    # Tile: rounded square with a diagonal azure-to-cobalt gradient.
    $inset = if ($small) { 0.5 } else { $size * 0.04 }
    $extent = $size - 2 * $inset
    $tile = New-RoundedRectPath $inset $inset $extent $extent ($extent * 0.23)
    $rect = [System.Drawing.RectangleF]::new($inset, $inset, $extent, $extent)
    $fill = [System.Drawing.Drawing2D.LinearGradientBrush]::new($rect, [System.Drawing.Color]::Black, [System.Drawing.Color]::Black, 45.0)
    $blend = [System.Drawing.Drawing2D.ColorBlend]::new(3)
    $blend.Colors = @(
        [System.Drawing.Color]::FromArgb(255, 72, 166, 255),
        [System.Drawing.Color]::FromArgb(255, 30, 116, 240),
        [System.Drawing.Color]::FromArgb(255, 18, 64, 196))
    $blend.Positions = @(0.0, 0.5, 1.0)
    $fill.InterpolationColors = $blend
    $g.FillPath($fill, $tile)

    if (-not $small) {
        # Soft light from the top-left corner.
        $glowRect = [System.Drawing.RectangleF]::new($inset - $extent * 0.25, $inset - $extent * 0.35, $extent * 1.1, $extent * 0.95)
        $glowPath = [System.Drawing.Drawing2D.GraphicsPath]::new()
        $glowPath.AddEllipse($glowRect)
        $glow = [System.Drawing.Drawing2D.PathGradientBrush]::new($glowPath)
        $glow.CenterColor = [System.Drawing.Color]::FromArgb(38, 255, 255, 255)
        $glow.SurroundColors = @([System.Drawing.Color]::FromArgb(0, 255, 255, 255))
        $g.SetClip($tile)
        $g.FillPath($glow, $glowPath)
        $g.ResetClip()
        $glow.Dispose(); $glowPath.Dispose()

    }

    # Darker rim for definition on light backgrounds.
    $rim = [System.Drawing.Pen]::new([System.Drawing.Color]::FromArgb(72, 8, 38, 120), [float][Math]::Max(1.0, $size / 96.0))
    $g.DrawPath($rim, $tile)
    $rim.Dispose()

    # Play mark: rounded, optically centred (the centroid of a triangle sits left of its box centre).
    $h = $extent * $(if ($small) { 0.56 } else { 0.54 })
    $w = $h * 0.9
    $cx = $size * 0.5 + $w * 0.1
    $cy = $size * 0.5
    $points = [System.Drawing.PointF[]]@(
        [System.Drawing.PointF]::new($cx - $w * 0.5, $cy - $h * 0.5),
        [System.Drawing.PointF]::new($cx + $w * 0.5, $cy),
        [System.Drawing.PointF]::new($cx - $w * 0.5, $cy + $h * 0.5))
    $tri = New-RoundedPolygonPath $points ($h * 0.13)

    if ($size -ge 48) {
        # Faked soft shadow: the mark offset downwards, traced with widening translucent strokes.
        $shadow = $tri.Clone()
        $offset = [System.Drawing.Drawing2D.Matrix]::new()
        $offset.Translate(0, $size * 0.025)
        $shadow.Transform($offset)
        for ($i = 4; $i -ge 1; $i--) {
            $pen = [System.Drawing.Pen]::new([System.Drawing.Color]::FromArgb(14, 0, 24, 90), [float]($size * 0.012 * $i))
            $pen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
            $g.DrawPath($pen, $shadow)
            $pen.Dispose()
        }
        $shadowFill = [System.Drawing.SolidBrush]::new([System.Drawing.Color]::FromArgb(40, 0, 24, 90))
        $g.FillPath($shadowFill, $shadow)
        $shadowFill.Dispose(); $shadow.Dispose(); $offset.Dispose()
    }

    $glyphRect = [System.Drawing.RectangleF]::new($cx - $w * 0.5, $cy - $h * 0.5, $w, $h)
    $glyph = if ($small) {
        [System.Drawing.SolidBrush]::new([System.Drawing.Color]::White)
    } else {
        [System.Drawing.Drawing2D.LinearGradientBrush]::new($glyphRect,
            [System.Drawing.Color]::FromArgb(255, 255, 255, 255),
            [System.Drawing.Color]::FromArgb(255, 226, 238, 255), 90.0)
    }
    $g.FillPath($glyph, $tri)

    $glyph.Dispose(); $tri.Dispose(); $fill.Dispose(); $tile.Dispose(); $g.Dispose()
    $ms = [System.IO.MemoryStream]::new()
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    return , $ms.ToArray()
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$frames = foreach ($s in $sizes) { , (New-IconFrame $s) }

$out = [System.IO.MemoryStream]::new()
$bw = [System.IO.BinaryWriter]::new($out)
$bw.Write([UInt16]0); $bw.Write([UInt16]1); $bw.Write([UInt16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $data = $frames[$i]
    $dim = if ($s -ge 256) { 0 } else { $s }
    $bw.Write([byte]$dim); $bw.Write([byte]$dim); $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([UInt16]1); $bw.Write([UInt16]32)
    $bw.Write([UInt32]$data.Length); $bw.Write([UInt32]$offset)
    $offset += $data.Length
}
foreach ($data in $frames) { $bw.Write($data) }
$bw.Flush()

$dir = Split-Path -Parent $OutputPath
if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir | Out-Null }
[System.IO.File]::WriteAllBytes((Resolve-Path -LiteralPath $dir).Path + '\' + (Split-Path -Leaf $OutputPath), $out.ToArray())
Write-Host "Wrote $OutputPath ($($out.Length) bytes, $($sizes.Count) frames)"
