# Regenerates assets\kolonka.ico (the app/installer icon): a plain speaker with sound waves drawn with GDI+.
# Original artwork, same glyph as src\Kolonka.App\IconFactory.cs; nothing derived from Apple/AirPlay assets.
# Usage: powershell -ExecutionPolicy Bypass -File scripts\make-icon.ps1
Add-Type -AssemblyName System.Drawing

function New-Frame([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.Clear([System.Drawing.Color]::Transparent)
    # Rounded blue tile
    $tile = New-Object System.Drawing.Drawing2D.GraphicsPath
    $r = $size * 0.22; $d = 2 * $r; $s = $size - 1
    $tile.AddArc(0, 0, $d, $d, 180, 90); $tile.AddArc($s - $d, 0, $d, $d, 270, 90)
    $tile.AddArc($s - $d, $s - $d, $d, $d, 0, 90); $tile.AddArc(0, $s - $d, $d, $d, 90, 90); $tile.CloseFigure()
    $g.FillPath((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 10, 108, 255))), $tile)
    $g.ScaleTransform($size / 32.0, $size / 32.0)
    $white = [System.Drawing.Color]::White
    $brush = New-Object System.Drawing.SolidBrush $white
    $pts = @((New-Object System.Drawing.PointF 3, 12), (New-Object System.Drawing.PointF 9, 12), (New-Object System.Drawing.PointF 17, 5),
             (New-Object System.Drawing.PointF 17, 27), (New-Object System.Drawing.PointF 9, 20), (New-Object System.Drawing.PointF 3, 20))
    $g.FillPolygon($brush, [System.Drawing.PointF[]]$pts)
    $pen = New-Object System.Drawing.Pen $white, 2.4
    $pen.StartCap = 'Round'; $pen.EndCap = 'Round'
    $g.DrawArc($pen, 11, 10, 12, 12, -50, 100)
    $g.DrawArc($pen, 6, 5, 22, 22, -50, 100)
    $g.Dispose()
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    return ,$ms.ToArray()
}

$sizes = 16, 24, 32, 48, 64, 128, 256
$frames = @(); foreach ($s in $sizes) { $frames += , (New-Frame $s) }

$out = New-Object System.IO.MemoryStream
$w = New-Object System.IO.BinaryWriter $out
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $len = $frames[$i].Length
    $dim = if ($s -ge 256) { 0 } else { $s }
    $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32); $w.Write([uint32]$len); $w.Write([uint32]$offset)
    $offset += $len
}
foreach ($f in $frames) { $w.Write($f) }
$w.Flush()

$dir = Join-Path (Split-Path $PSScriptRoot -Parent) 'assets'
New-Item -ItemType Directory -Force $dir | Out-Null
[System.IO.File]::WriteAllBytes((Join-Path $dir 'kolonka.ico'), $out.ToArray())
Write-Host "wrote $(Join-Path $dir 'kolonka.ico') ($($out.Length) bytes)"
