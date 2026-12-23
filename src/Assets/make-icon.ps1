# Draws the DropLane icon: a dashed lane between two arrows. Writes droplane.ico and icon-180.png.
Add-Type -AssemblyName System.Drawing
function New-Png([int]$s, [bool]$round) {
  $b = New-Object Drawing.Bitmap $s, $s
  $g = [Drawing.Graphics]::FromImage($b); $g.SmoothingMode = 'AntiAlias'; $u = $s / 100.0
  $pine = New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(18, 55, 42))
  if ($round) {
    $p = New-Object Drawing.Drawing2D.GraphicsPath; $r = 44 * $u; $e = $s - $r
    $p.AddArc(0, 0, $r, $r, 180, 90); $p.AddArc($e, 0, $r, $r, 270, 90)
    $p.AddArc($e, $e, $r, $r, 0, 90); $p.AddArc(0, $e, $r, $r, 90, 90); $p.CloseFigure()
    $g.FillPath($pine, $p)
  } else { $g.FillRectangle($pine, 0, 0, $s, $s) }
  function Arrow($color, $x, $up) {
    $pen = New-Object Drawing.Pen $color, (11 * $u); $pen.StartCap = 'Round'; $pen.EndCap = 'Round'; $pen.LineJoin = 'Round'
    $tip = 24; $tail = 76; $d = 14; if (-not $up) { $tip = 76; $tail = 24; $d = -14 }
    $g.DrawLine($pen, [single]($x*$u), [single]($tail*$u), [single]($x*$u), [single]($tip*$u))
    $pts = [Drawing.PointF[]]@((New-Object Drawing.PointF (($x-14)*$u), (($tip+$d)*$u)), (New-Object Drawing.PointF ($x*$u), ($tip*$u)), (New-Object Drawing.PointF (($x+14)*$u), (($tip+$d)*$u)))
    $g.DrawLines($pen, $pts)
  }
  Arrow ([Drawing.Color]::FromArgb(246,185,59)) 30 $true
  Arrow ([Drawing.Color]::FromArgb(140,199,232)) 70 $false
  $g.Dispose(); $m = New-Object IO.MemoryStream; $b.Save($m, [Drawing.Imaging.ImageFormat]::Png); ,$m.ToArray()
}
[IO.File]::WriteAllBytes("$PSScriptRoot\icon-180.png", (New-Png 180 $false))
$sizes = 16, 24, 32, 48, 64, 256; $pngs = $sizes | ForEach-Object { ,(New-Png $_ $true) }
$o = New-Object IO.MemoryStream; $w = New-Object IO.BinaryWriter $o
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count); $off = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
  $d = [byte]($sizes[$i] % 256); $w.Write($d); $w.Write($d); $w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]32)
  $w.Write([uint32]$pngs[$i].Length); $w.Write([uint32]$off); $off += $pngs[$i].Length
}
foreach ($p in $pngs) { $w.Write([byte[]]$p) }
[IO.File]::WriteAllBytes("$PSScriptRoot\droplane.ico", $o.ToArray())
