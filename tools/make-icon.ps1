# Собирает app.ico из logo.txt. Размеры до 96 px хранятся без сжатия: PNG в малых размерах Chrome в списке загрузок не показывает.
param([string]$Preview)
Add-Type -AssemblyName System.Drawing
$root = Split-Path $PSScriptRoot
$paths = [IO.File]::ReadAllLines("$PSScriptRoot\logo.txt")
$inv = [Globalization.CultureInfo]::InvariantCulture

function New-Image([int]$n) {
    $b = New-Object Drawing.Bitmap $n, $n
    $g = [Drawing.Graphics]::FromImage($b); $g.SmoothingMode = 'AntiAlias'; $g.PixelOffsetMode = 'HighQuality'
    $g.ScaleTransform($n / 256.0, $n / 256.0)
    $box = New-Object Drawing.Drawing2D.GraphicsPath
    $m = if ($n -le 24) { 0 } else { 8 }; $d = 112; $e = 256 - $m - $d
    $box.AddArc($m, $m, $d, $d, 180, 90); $box.AddArc($e, $m, $d, $d, 270, 90); $box.AddArc($e, $e, $d, $d, 0, 90); $box.AddArc($m, $e, $d, $d, 90, 90); $box.CloseFigure()
    $fill = New-Object Drawing.Drawing2D.LinearGradientBrush (New-Object Drawing.PointF 0, 0), (New-Object Drawing.PointF 256, 256), ([Drawing.Color]::FromArgb(217, 119, 87)), ([Drawing.Color]::FromArgb(168, 72, 42))
    $g.FillPath($fill, $box)
    $white = New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(255, 250, 244))
    $src = if ($n -le 32) { $paths[1] } else { $paths[0] }
    $k = if ($n -le 32) { 2.2 } else { 1.95 }; $o = 128 - 50 * $k
    foreach ($poly in $src.Substring(3).Split('M') | Where-Object { $_.Trim() }) {
        $pts = $poly.Replace('Z', '').Trim() -split ' L' | ForEach-Object { $c = $_.Split(','); New-Object Drawing.PointF ($o + $k * [single]::Parse($c[0], $inv)), ($o + $k * [single]::Parse($c[1], $inv)) }
        $g.FillPolygon($white, [Drawing.PointF[]]$pts)
    }
    $g.Dispose(); $b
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
