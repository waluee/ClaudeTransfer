# Собирает app.ico: логотипы Claude и ChatGPT, между ними круговая стрелка. Размеры до 96 px хранятся без сжатия: PNG в малых размерах Chrome в списке загрузок не показывает.
param([string]$Preview)
Add-Type -AssemblyName System.Drawing, PresentationCore, WindowsBase
$root = Split-Path $PSScriptRoot
$logo = @{}; foreach ($x in ([xml](Get-Content "$root\Logo.xaml" -Raw -Encoding UTF8)).ResourceDictionary.Geometry) { $logo[$x.Key] = [Windows.Media.Geometry]::Parse($x.InnerText) }
function Get-Brush($c) { New-Object Windows.Media.SolidColorBrush ([Windows.Media.ColorConverter]::ConvertFromString($c)) }

function New-Image([int]$n) {
    $small = $n -le 32
    $v = New-Object Windows.Media.DrawingVisual; $g = $v.RenderOpen()
    $g.PushTransform((New-Object Windows.Media.ScaleTransform ($n / 256), ($n / 256)))
    $m = if ($small) { 0 } else { 8 }; $line = 256 / $n * [Math]::Max(1, $n / 96)
    $edge = New-Object Windows.Media.Pen (Get-Brush '#CFC9BC'), $line; $e = $m + $line / 2
    $g.DrawRoundedRectangle((Get-Brush '#FFFDF9'), $edge, (New-Object Windows.Rect $e, $e, (256 - 2 * $e), (256 - 2 * $e)), 54, 54)
    # Логотипы по диагонали. В мелких размерах крупнее
    $size = if ($small) { 122 } else { 106 }; $far = if ($small) { 12 } else { 29 }
    foreach ($i in @('LogoClaude', '#D97757', $far), @('LogoGpt', '#0E8F70', (256 - $far - $size))) {
        $o = $logo[$i[0]]; $r = $o.Bounds; $z = $size / [Math]::Max($r.Width, $r.Height)
        $g.PushTransform((New-Object Windows.Media.MatrixTransform $z, 0, 0, $z, ($i[2] + ($size - $r.Width * $z) / 2 - $r.X * $z), ($i[2] + ($size - $r.Height * $z) / 2 - $r.Y * $z)))
        $g.DrawGeometry((Get-Brush $i[1]), $null, $o); $g.Pop()
    }
    # Две половины круговой стрелки в свободных углах
    $ink = Get-Brush '#4A4640'; $pen = New-Object Windows.Media.Pen $ink, $(if ($small) { 22 } else { 15 }); $pen.StartLineCap = 'Round'
    $arc = [Windows.Media.Geometry]::Parse('M152,48 A84,84 0 0 1 206,92'); $tip = [Windows.Media.Geometry]::Parse($(if ($small) { 'M176,98 L236,84 L217,130 Z' } else { 'M182,98 L230,82 L217,122 Z' }))
    foreach ($turn in 0, 180) { $g.PushTransform((New-Object Windows.Media.RotateTransform $turn, 128, 128)); $g.DrawGeometry($null, $pen, $arc); $g.DrawGeometry($ink, $null, $tip); $g.Pop() }
    $g.Close()
    $t = New-Object Windows.Media.Imaging.RenderTargetBitmap $n, $n, 96, 96, ([Windows.Media.PixelFormats]::Pbgra32); $t.Render($v)
    $png = New-Object Windows.Media.Imaging.PngBitmapEncoder; $png.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($t))
    $s = New-Object IO.MemoryStream; $png.Save($s); New-Object Drawing.Bitmap $s
}

function Get-Dib($b) {
    $n = $b.Width; $s = New-Object IO.MemoryStream; $w = New-Object IO.BinaryWriter $s
    $w.Write([int]40); $w.Write([int]$n); $w.Write([int]($n * 2)); $w.Write([int16]1); $w.Write([int16]32); 1..6 | ForEach-Object { $w.Write([int]0) }
    $bits = $b.LockBits((New-Object Drawing.Rectangle 0, 0, $n, $n), 'ReadOnly', 'Format32bppArgb')
    $row = New-Object byte[] ($n * 4)
    for ($y = $n - 1; $y -ge 0; $y--) { [Runtime.InteropServices.Marshal]::Copy([IntPtr]($bits.Scan0.ToInt64() + $y * $bits.Stride), $row, 0, $row.Length); $w.Write($row) }
    $b.UnlockBits($bits)
    $w.Write((New-Object byte[] ([int][Math]::Ceiling($n / 32) * 4 * $n)))  # маска: прозрачность берётся из альфа-канала
    , $s.ToArray()
}

$list = foreach ($n in 16, 20, 24, 32, 40, 48, 64, 96, 256) {
    $b = New-Image $n
    if ($Preview) { $b.Save("$Preview\$n.png") }
    if ($n -eq 256) { $s = New-Object IO.MemoryStream; $b.Save($s, 'Png'); $data = $s.ToArray() } else { $data = Get-Dib $b }
    [pscustomobject]@{ N = $n; Data = $data }
}
$w = New-Object IO.BinaryWriter ([IO.File]::Create("$root\app.ico"))
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$list.Count); $at = 6 + 16 * $list.Count
foreach ($i in $list) { $d = [byte]($i.N % 256); $w.Write($d); $w.Write($d); $w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]32); $w.Write([uint32]$i.Data.Length); $w.Write([uint32]$at); $at += $i.Data.Length }
foreach ($i in $list) { $w.Write([byte[]]$i.Data) }
$w.Close()
