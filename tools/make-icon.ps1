# Generates src\app.ico (PNG-compressed multi-size icon) with System.Drawing. Run once; the .ico is committed.
Add-Type -AssemblyName System.Drawing
$root = Split-Path $PSScriptRoot -Parent
$sizes = 16, 24, 32, 48, 64, 128, 256
$pngs = @()
foreach ($s in $sizes) {
    $bmp = New-Object Drawing.Bitmap $s, $s
    $g = [Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'; $g.TextRenderingHint = 'AntiAliasGridFit'
    $m = [math]::Max(1, $s * 0.06)
    $w = $s - 2 * $m; $h = $s * 0.62; $y = ($s - $h) / 2
    $r = [math]::Max(2, $s * 0.14)
    $path = New-Object Drawing.Drawing2D.GraphicsPath
    $path.AddArc($m, $y, $r, $r, 180, 90); $path.AddArc($m + $w - $r, $y, $r, $r, 270, 90)
    $path.AddArc($m + $w - $r, $y + $h - $r, $r, $r, 0, 90); $path.AddArc($m, $y + $h - $r, $r, $r, 90, 90); $path.CloseFigure()
    $brush = New-Object Drawing.Drawing2D.LinearGradientBrush ([Drawing.PointF]::new(0, $y)), ([Drawing.PointF]::new(0, $y + $h)), ([Drawing.Color]::FromArgb(255, 58, 76, 110)), ([Drawing.Color]::FromArgb(255, 30, 40, 62))
    $g.FillPath($brush, $path)
    # read-only LED (green) and slot line
    $led = [math]::Max(2, $s * 0.1)
    $g.FillEllipse((New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(255, 80, 220, 120))), $m + $w - $led * 2.2, $y + $h - $led * 1.9, $led, $led)
    if ($s -ge 32) {
        $font = New-Object Drawing.Font 'Segoe UI', ([float]($s * 0.24)), ([Drawing.FontStyle]::Bold), ([Drawing.GraphicsUnit]::Pixel)
        $fmt = New-Object Drawing.StringFormat; $fmt.Alignment = 'Center'; $fmt.LineAlignment = 'Center'
        $g.DrawString('ext4', $font, [Drawing.Brushes]::White, (New-Object Drawing.RectangleF $m, ($y - $s * 0.06), $w, $h), $fmt)
    } else {
        $pen = New-Object Drawing.Pen ([Drawing.Color]::FromArgb(200, 255, 255, 255)), ([float][math]::Max(1, $s * 0.08))
        $g.DrawLine($pen, $m + $w * 0.18, $y + $h * 0.42, $m + $w * 0.7, $y + $h * 0.42)
    }
    $g.Dispose()
    $ms = New-Object IO.MemoryStream
    if ($s -ge 256) {
        $bmp.Save($ms, [Drawing.Imaging.ImageFormat]::Png)   # 256px frames are PNG by convention
    } else {
        # Classic 32-bit DIB frame: BITMAPINFOHEADER (height doubled), BGRA rows bottom-up, then a 1-bit AND mask
        $w2 = New-Object IO.BinaryWriter $ms
        $w2.Write([uint32]40); $w2.Write([int32]$s); $w2.Write([int32]($s * 2)); $w2.Write([uint16]1); $w2.Write([uint16]32)
        $w2.Write([uint32]0); $w2.Write([uint32]0); $w2.Write([int32]0); $w2.Write([int32]0); $w2.Write([uint32]0); $w2.Write([uint32]0)
        for ($yy = $s - 1; $yy -ge 0; $yy--) { for ($xx = 0; $xx -lt $s; $xx++) { $c = $bmp.GetPixel($xx, $yy); $w2.Write([byte]$c.B); $w2.Write([byte]$c.G); $w2.Write([byte]$c.R); $w2.Write([byte]$c.A) } }
        $maskRow = [int]([math]::Ceiling($s / 32.0) * 4)
        $w2.Write((New-Object byte[] ($maskRow * $s)))
        $w2.Flush()
    }
    $pngs += , $ms.ToArray()
    $bmp.Dispose()
}
$out = New-Object IO.MemoryStream
$bw = New-Object IO.BinaryWriter $out
$bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $d = if ($s -ge 256) { 0 } else { $s }
    $bw.Write([byte]$d); $bw.Write([byte]$d); $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([uint16]1); $bw.Write([uint16]32); $bw.Write([uint32]$pngs[$i].Length); $bw.Write([uint32]$offset)
    $offset += $pngs[$i].Length
}
foreach ($p in $pngs) { $bw.Write($p) }
[IO.File]::WriteAllBytes((Join-Path $root 'src\app.ico'), $out.ToArray())
Write-Host "Wrote src\app.ico"
