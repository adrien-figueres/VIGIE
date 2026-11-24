# Génère la mascotte de Vigie (une chouette guetteuse) sans dépendance :
#   vigie.ico (16 à 256 px), vigie-mascotte.svg et vigie-mascotte-512.png.
# Les mêmes tracés servent aux trois sorties. À relancer seulement si la mascotte change.
Add-Type -AssemblyName PresentationCore, WindowsBase, PresentationFramework

# Tout est dessiné dans un carré de 256 unités. Chaque forme : tracé (syntaxe SVG), remplissage,
# et la taille minimale à partir de laquelle elle apparaît (les détails disparaissent en 16 px).
$grad = @{ id = 'plume'; from = '#2B2370'; to = '#0E1A33' }
$shapes = @(
    # Corps et aigrettes
    @{ d = 'M44,78 L50,14 L104,50 Q128,44 152,50 L206,14 L212,78 Q240,118 234,166 Q224,246 128,248 Q32,246 22,166 Q16,118 44,78 Z'; fill = 'grad'; min = 0 }
    @{ d = 'M44,78 L50,14 L104,50 Q128,44 152,50 L206,14 L212,78 Q240,118 234,166 Q224,246 128,248 Q32,246 22,166 Q16,118 44,78 Z'; stroke = '#5B4FD6'; width = 7; min = 24 }
    # Ailes
    @{ d = 'M30,138 Q8,196 56,232 Q62,188 30,138 Z'; fill = '#3A3290'; min = 32 }
    @{ d = 'M226,138 Q248,196 200,232 Q194,188 226,138 Z'; fill = '#3A3290'; min = 32 }
    # Ventre et plumes en chevrons
    @{ d = 'M128,166 Q186,170 184,214 Q176,242 128,244 Q80,242 72,214 Q70,170 128,166 Z'; fill = '#3A3290'; min = 24 }
    @{ d = 'M106,196 Q116,206 126,196 M130,196 Q140,206 150,196 M118,218 Q128,228 138,218'; stroke = '#6E63D8'; width = 6; min = 48 }
    # Disque facial
    @{ d = 'M128,84 Q92,66 64,82 Q30,104 40,146 Q52,184 92,180 Q116,178 128,164 Q140,178 164,180 Q204,184 216,146 Q226,104 192,82 Q164,66 128,84 Z'; fill = '#E9F1FF'; min = 0 }
    # Iris, pupilles, reflets
    @{ c = 88, 126, 36; fill = '#3CF2B0'; min = 0 }
    @{ c = 168, 126, 36; fill = '#3CF2B0'; min = 0 }
    @{ c = 92, 128, 20; fill = '#0A1428'; min = 0 }
    @{ c = 164, 128, 20; fill = '#0A1428'; min = 0 }
    @{ c = 82, 114, 8; fill = '#FFFFFF'; min = 24 }
    @{ c = 158, 114, 8; fill = '#FFFFFF'; min = 24 }
    @{ c = 100, 140, 3.5; fill = '#FFFFFF'; min = 48 }
    @{ c = 176, 140, 3.5; fill = '#FFFFFF'; min = 48 }
    # Bec
    @{ d = 'M114,158 Q128,152 142,158 Q136,176 128,182 Q120,176 114,158 Z'; fill = '#FFB547'; min = 0 }
    # Joues
    @{ e = 52, 178, 12, 8; fill = '#FF7AA8'; opacity = 0.55; min = 32 }
    @{ e = 204, 178, 12, 8; fill = '#FF7AA8'; opacity = 0.55; min = 32 }
    # Pattes
    @{ d = 'M94,238 Q100,254 110,240 Q116,254 122,238 Z M134,238 Q140,254 146,240 Q156,254 162,238 Z'; fill = '#FFB547'; min = 24 }
)

function Geometry($s) {
    if ($s.c) { return New-Object Windows.Media.EllipseGeometry (New-Object Windows.Point $s.c[0], $s.c[1]), $s.c[2], $s.c[2] }
    if ($s.e) { return New-Object Windows.Media.EllipseGeometry (New-Object Windows.Point $s.e[0], $s.e[1]), $s.e[2], $s.e[3] }
    return [Windows.Media.Geometry]::Parse($s.d)
}
function Brush($hex) { New-Object Windows.Media.SolidColorBrush ([Windows.Media.ColorConverter]::ConvertFromString($hex)) }

function Render([int]$px) {
    $dv = New-Object Windows.Media.DrawingVisual
    $dc = $dv.RenderOpen()
    $dc.PushTransform((New-Object Windows.Media.ScaleTransform ($px / 256.0), ($px / 256.0)))
    foreach ($s in $shapes) {
        if ($px -lt $s.min) { continue }
        if ($s.opacity) { $dc.PushOpacity($s.opacity) }
        $g = Geometry $s
        if ($s.stroke) {
            $pen = New-Object Windows.Media.Pen (Brush $s.stroke), $s.width
            $pen.StartLineCap = 'Round'; $pen.EndLineCap = 'Round'
            $dc.DrawGeometry($null, $pen, $g)
        } elseif ($s.fill -eq 'grad') {
            $b = New-Object Windows.Media.LinearGradientBrush ([Windows.Media.ColorConverter]::ConvertFromString($grad.from)), ([Windows.Media.ColorConverter]::ConvertFromString($grad.to)), 90
            $dc.DrawGeometry($b, $null, $g)
        } else {
            $dc.DrawGeometry((Brush $s.fill), $null, $g)
        }
        if ($s.opacity) { $dc.Pop() }
    }
    $dc.Pop(); $dc.Close()
    $rtb = New-Object Windows.Media.Imaging.RenderTargetBitmap $px, $px, 96, 96, ([Windows.Media.PixelFormats]::Pbgra32)
    $rtb.Render($dv)
    $enc = New-Object Windows.Media.Imaging.PngBitmapEncoder
    $enc.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($rtb))
    $ms = New-Object IO.MemoryStream
    $enc.Save($ms)
    , $ms.ToArray()
}

# ICO multi-tailles (images PNG intégrées)
$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$pngs = foreach ($s in $sizes) { , (Render $s) }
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

# Grand PNG pour le site et la documentation
[IO.File]::WriteAllBytes((Join-Path $PSScriptRoot 'vigie-mascotte-512.png'), (Render 512))

# SVG équivalent
$inv = [Globalization.CultureInfo]::InvariantCulture
$svg = New-Object Text.StringBuilder
[void]$svg.AppendLine('<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 256 256" width="256" height="256">')
[void]$svg.AppendLine("  <defs><linearGradient id=`"$($grad.id)`" x1=`"0`" y1=`"0`" x2=`"0`" y2=`"1`"><stop offset=`"0`" stop-color=`"$($grad.from)`"/><stop offset=`"1`" stop-color=`"$($grad.to)`"/></linearGradient></defs>")
foreach ($s in $shapes) {
    $fill = if ($s.fill -eq 'grad') { "url(#$($grad.id))" } elseif ($s.stroke) { 'none' } else { $s.fill }
    $extra = ''
    if ($s.stroke) { $extra += " stroke=`"$($s.stroke)`" stroke-width=`"$($s.width)`" stroke-linecap=`"round`"" }
    if ($s.opacity) { $extra += " opacity=`"$($s.opacity.ToString($inv))`"" }
    if ($s.c) { $line = '  <circle cx="{0}" cy="{1}" r="{2}" fill="{3}"{4}/>' -f ($s.c[0].ToString($inv)), ($s.c[1].ToString($inv)), ($s.c[2].ToString($inv)), $fill, $extra }
    elseif ($s.e) { $line = '  <ellipse cx="{0}" cy="{1}" rx="{2}" ry="{3}" fill="{4}"{5}/>' -f $s.e[0], $s.e[1], $s.e[2], $s.e[3], $fill, $extra }
    else { $line = "  <path d=`"$($s.d)`" fill=`"$fill`"$extra/>" }
    [void]$svg.AppendLine($line)
}
[void]$svg.AppendLine('</svg>')
[IO.File]::WriteAllText((Join-Path $PSScriptRoot 'vigie-mascotte.svg'), $svg.ToString(), (New-Object Text.UTF8Encoding $false))

# Version vectorielle pour l'interface (Themes/Mascot.xaml, clé Img.Mascot), nette à toutes les tailles.
$x = New-Object Text.StringBuilder
[void]$x.AppendLine('<!-- Généré par Assets/make-icon.ps1 : ne pas modifier à la main. -->')
[void]$x.AppendLine('<ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">')
[void]$x.AppendLine('    <DrawingImage x:Key="Img.Mascot"><DrawingImage.Drawing><DrawingGroup>')
# Cadre transparent : garde la mascotte centrée dans son carré de 256.
[void]$x.AppendLine('        <GeometryDrawing Brush="Transparent" Geometry="M0,0 H256 V256 H0 Z" />')
foreach ($s in $shapes) {
    if ($s.c) { $geo = 'EllipseGeometry Center="{0},{1}" RadiusX="{2}" RadiusY="{2}"' -f ($s.c[0].ToString($inv)), ($s.c[1].ToString($inv)), ($s.c[2].ToString($inv)) }
    elseif ($s.e) { $geo = 'EllipseGeometry Center="{0},{1}" RadiusX="{2}" RadiusY="{3}"' -f $s.e[0], $s.e[1], $s.e[2], $s.e[3] }
    else { $geo = $null }
    $op = if ($s.opacity) { " Opacity=`"$($s.opacity.ToString($inv))`"" } else { '' }
    if ($s.stroke) {
        $head = "        <GeometryDrawing><GeometryDrawing.Pen><Pen Brush=`"$($s.stroke)`" Thickness=`"$($s.width)`" StartLineCap=`"Round`" EndLineCap=`"Round`" /></GeometryDrawing.Pen>"
    } elseif ($s.fill -eq 'grad') {
        $head = "        <GeometryDrawing><GeometryDrawing.Brush><LinearGradientBrush StartPoint=`"0,0`" EndPoint=`"0,1`"><GradientStop Offset=`"0`" Color=`"$($grad.from)`" /><GradientStop Offset=`"1`" Color=`"$($grad.to)`" /></LinearGradientBrush></GeometryDrawing.Brush>"
    } else {
        $head = "        <GeometryDrawing><GeometryDrawing.Brush><SolidColorBrush Color=`"$($s.fill)`"$op /></GeometryDrawing.Brush>"
    }
    $body = if ($geo) { "<GeometryDrawing.Geometry><$geo /></GeometryDrawing.Geometry>" } else { "<GeometryDrawing.Geometry>$($s.d)</GeometryDrawing.Geometry>" }
    [void]$x.AppendLine("$head$body</GeometryDrawing>")
}
[void]$x.AppendLine('    </DrawingGroup></DrawingImage.Drawing></DrawingImage>')
[void]$x.AppendLine('</ResourceDictionary>')
[IO.File]::WriteAllText((Join-Path $PSScriptRoot '..\Themes\Mascot.xaml'), $x.ToString(), (New-Object Text.UTF8Encoding $true))
