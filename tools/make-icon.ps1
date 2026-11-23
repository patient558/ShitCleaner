# Generates app.ico (16..256 px, PNG-compressed entries) with the same broom-in-green-circle
# drawing the window uses. Run once; build.cmd embeds the result into ShitCleaner.exe.
Add-Type -AssemblyName System.Drawing
$out = Join-Path (Split-Path $PSScriptRoot -Parent) "app.ico"
$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256

function Draw-Icon([int]$n) {
    $bmp = New-Object System.Drawing.Bitmap $n, $n, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)
    $k = $n / 32.0
    $g.ScaleTransform($k, $k)
    $green = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(22, 163, 74))
    $g.FillEllipse($green, 1, 1, 30, 30)
    $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::White), 3
    $pen.StartCap = $pen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
    $g.DrawLine($pen, 21, 6, 13, 18)
    $g.DrawLine($pen, 9, 17, 18, 24)
    $white = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::White)
    $pts = [System.Drawing.PointF[]]@(
        (New-Object System.Drawing.PointF 8, 18), (New-Object System.Drawing.PointF 17, 25),
        (New-Object System.Drawing.PointF 11, 28), (New-Object System.Drawing.PointF 5, 23))
    $g.FillPolygon($white, $pts)
    $g.Dispose(); $green.Dispose(); $pen.Dispose(); $white.Dispose()
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    return ,$ms.ToArray()
}

$images = foreach ($s in $sizes) { ,(Draw-Icon $s) }
$fs = [System.IO.File]::Create($out)
$w = New-Object System.IO.BinaryWriter $fs
$w.Write([UInt16]0); $w.Write([UInt16]1); $w.Write([UInt16]$sizes.Count)   # ICONDIR
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {                                      # ICONDIRENTRY
    $s = $sizes[$i]; $len = $images[$i].Length
    $w.Write([byte]($(if ($s -ge 256) { 0 } else { $s }))); $w.Write([byte]($(if ($s -ge 256) { 0 } else { $s })))
    $w.Write([byte]0); $w.Write([byte]0); $w.Write([UInt16]1); $w.Write([UInt16]32)
    $w.Write([UInt32]$len); $w.Write([UInt32]$offset)
    $offset += $len
}
foreach ($img in $images) { $w.Write($img) }
$w.Close()
Write-Output "Written: $out"
