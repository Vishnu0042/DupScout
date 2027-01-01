# Draws the DupScout application icon (original artwork: two overlapping picture cards = the duplicate, a magnifying glass = the scout, on a blue tile)
# at every size Windows asks for and writes DupScout.ico (16-128 px as 32-bit bitmaps, 256 px as PNG) plus DupScout-256.png and DupScout-64.png next to this script.
# Run with Windows PowerShell 5.1:  powershell -NoProfile -ExecutionPolicy Bypass -File make-icon.ps1
Add-Type -AssemblyName System.Drawing
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot

function RoundRect([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = 2 * $r
    $p.AddArc($x, $y, $d, $d, 180, 90); $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90); $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure(); return $p
}

function Draw([int]$s) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'; $g.PixelOffsetMode = 'HighQuality'; $g.CompositingQuality = 'HighQuality'
    $g.ScaleTransform($s / 256.0, $s / 256.0)
    $small = $s -le 24
    # tile
    $tile = RoundRect 8 8 240 240 52
    $grad = New-Object System.Drawing.Drawing2D.LinearGradientBrush (New-Object System.Drawing.PointF 8, 8), (New-Object System.Drawing.PointF 248, 248), ([System.Drawing.Color]::FromArgb(255, 47, 128, 237)), ([System.Drawing.Color]::FromArgb(255, 14, 70, 156))
    $g.FillPath($grad, $tile)
    # back card (the original) and front card (its copy)
    $back = if ($small) { RoundRect 40 34 118 140 18 } else { RoundRect 44 38 112 134 16 }
    $g.FillPath((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(150, 255, 255, 255))), $back)
    $front = if ($small) { RoundRect 80 70 118 140 18 } else { RoundRect 78 70 112 134 16 }
    $g.FillPath([System.Drawing.Brushes]::White, $front)
    if (-not $small) {
        # a small picture on the front card: sun and hills
        $g.FillEllipse((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 255, 183, 3))), 96, 88, 26, 26)
        $hill = New-Object System.Drawing.Drawing2D.GraphicsPath
        $hill.AddPolygon([System.Drawing.PointF[]]@((New-Object System.Drawing.PointF 90, 180), (New-Object System.Drawing.PointF 122, 132), (New-Object System.Drawing.PointF 144, 158), (New-Object System.Drawing.PointF 160, 142), (New-Object System.Drawing.PointF 178, 180)))
        $g.FillPath((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 120, 170, 240))), $hill)
    }
    # magnifying glass
    $amber = [System.Drawing.Color]::FromArgb(255, 255, 190, 40)
    $lw = if ($small) { 22 } else { 16 }
    $g.FillEllipse((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(70, 255, 255, 255))), 138, 136, 76, 76)
    $ring = New-Object System.Drawing.Pen $amber, $lw
    $g.DrawEllipse($ring, 138, 136, 76, 76)
    $handle = New-Object System.Drawing.Pen $amber, ($lw + 8)
    $handle.StartCap = 'Round'; $handle.EndCap = 'Round'
    $g.DrawLine($handle, 204, 202, 230, 228)
    $g.Dispose()
    return $bmp
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
# 256 px as PNG; smaller sizes as classic 32-bit bitmaps (BITMAPINFOHEADER + BGRA rows bottom-up + empty AND mask): every Windows component reads those
function Dib([System.Drawing.Bitmap]$b) {
    $s = $b.Width; $ms = New-Object System.IO.MemoryStream; $bw = New-Object System.IO.BinaryWriter $ms
    $maskRow = [int]([Math]::Ceiling($s / 32.0) * 4)
    $bw.Write([uint32]40); $bw.Write([int32]$s); $bw.Write([int32](2 * $s)); $bw.Write([uint16]1); $bw.Write([uint16]32); $bw.Write([uint32]0)
    $bw.Write([uint32]($s * $s * 4 + $maskRow * $s)); $bw.Write([int32]0); $bw.Write([int32]0); $bw.Write([uint32]0); $bw.Write([uint32]0)
    for ($y = $s - 1; $y -ge 0; $y--) { for ($x = 0; $x -lt $s; $x++) { $c = $b.GetPixel($x, $y); $bw.Write([byte]$c.B); $bw.Write([byte]$c.G); $bw.Write([byte]$c.R); $bw.Write([byte]$c.A) } }
    $bw.Write((New-Object byte[] ($maskRow * $s))); $bw.Flush(); return , $ms.ToArray()
}
$pngs = foreach ($s in $sizes) {
    $b = Draw $s
    if ($s -in 64, 256) { $b.Save((Join-Path $here "DupScout-$s.png"), [System.Drawing.Imaging.ImageFormat]::Png) }
    if ($s -ge 256) { $ms = New-Object System.IO.MemoryStream; $b.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png); $data = $ms.ToArray() } else { $data = Dib $b }
    $b.Dispose(); , $data
}

# ICO container: header, one 16-byte directory entry per size, then the PNG images
$out = New-Object System.IO.MemoryStream
$w = New-Object System.IO.BinaryWriter $out
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $d = $pngs[$i]
    $w.Write([byte]($(if ($s -ge 256) { 0 } else { $s }))); $w.Write([byte]($(if ($s -ge 256) { 0 } else { $s })))
    $w.Write([byte]0); $w.Write([byte]0); $w.Write([uint16]1); $w.Write([uint16]32)
    $w.Write([uint32]$d.Length); $w.Write([uint32]$offset); $offset += $d.Length
}
foreach ($d in $pngs) { $w.Write($d) }
$w.Flush()
[System.IO.File]::WriteAllBytes((Join-Path $here 'DupScout.ico'), $out.ToArray())
"wrote DupScout.ico ($($out.Length) bytes, sizes $($sizes -join ', ')) and DupScout-64.png, DupScout-256.png"
