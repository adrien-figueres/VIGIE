# Génère vigie.ico (orbite + étoile) sans dépendance. À relancer seulement si le logo change.
Add-Type -AssemblyName System.Drawing
$sizes = 16, 32, 48, 256
$pngs = foreach ($s in $sizes) {
    $bmp = New-Object Drawing.Bitmap $s, $s
    $g = [Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.Clear([Drawing.Color]::Transparent)
    $rect = New-Object Drawing.RectangleF 0, 0, $s, $s
    $brush = New-Object Drawing.Drawing2D.LinearGradientBrush $rect, ([Drawing.Color]::FromArgb(255, 8, 20, 32)), ([Drawing.Color]::FromArgb(255, 22, 16, 58)), 45
    $g.FillEllipse($brush, 0, 0, $s - 1, $s - 1)
    $w = [Math]::Max(1.2, $s * 0.055)
    $pen = New-Object Drawing.Pen ([Drawing.Color]::FromArgb(255, 60, 242, 176)), $w
    $g.TranslateTransform($s / 2, $s / 2)
    $g.RotateTransform(-28)
    $g.DrawEllipse($pen, -$s * 0.40, -$s * 0.19, $s * 0.80, $s * 0.38)
    $g.ResetTransform()
    $core = [Drawing.Brushes]::White
    $r = $s * 0.13
    $g.FillEllipse($core, $s / 2 - $r, $s / 2 - $r, $r * 2, $r * 2)
    $sat = New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(255, 138, 123, 255))
    $r2 = $s * 0.075
    $g.FillEllipse($sat, $s * 0.79 - $r2, $s * 0.29 - $r2, $r2 * 2, $r2 * 2)
    $g.Dispose()
    $ms = New-Object IO.MemoryStream
    $bmp.Save($ms, [Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    , $ms.ToArray()
}
$out = New-Object IO.MemoryStream
$w = New-Object IO.BinaryWriter $out
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $b = if ($s -ge 256) { 0 } else { $s }
    $w.Write([byte]$b); $w.Write([byte]$b); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32)
    $w.Write([uint32]$pngs[$i].Length); $w.Write([uint32]$offset)
    $offset += $pngs[$i].Length
}
foreach ($p in $pngs) { $w.Write($p) }
[IO.File]::WriteAllBytes((Join-Path $PSScriptRoot 'vigie.ico'), $out.ToArray())
