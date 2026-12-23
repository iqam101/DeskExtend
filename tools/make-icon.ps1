# Draws Assets\app.ico in every size Windows uses.
Add-Type -AssemblyName System.Drawing
function Round($x,$y,$w,$h,$r){ $p=New-Object Drawing.Drawing2D.GraphicsPath; $d=2*$r
 $p.AddArc($x,$y,$d,$d,180,90);$p.AddArc($x+$w-$d,$y,$d,$d,270,90);$p.AddArc($x+$w-$d,$y+$h-$d,$d,$d,0,90);$p.AddArc($x,$y+$h-$d,$d,$d,90,90);$p.CloseFigure();$p }
function Fill($g,$c,$p){ $b=New-Object Drawing.SolidBrush ([Drawing.ColorTranslator]::FromHtml($c)); $g.FillPath($b,$p); $b.Dispose() }
$sizes=16,20,24,32,48,64,128,256; $images=@()
foreach($s in $sizes){
 $b=New-Object Drawing.Bitmap $s,$s; $g=[Drawing.Graphics]::FromImage($b); $g.SmoothingMode='AntiAlias'; $g.ScaleTransform($s/256,$s/256)
 Fill $g '#181B1F' (Round 4 4 248 248 56)
 Fill $g '#6B737E' (Round 40 52 136 100 16)
 Fill $g '#181B1F' (Round 78 96 150 114 24)
 Fill $g '#ECEDEE' (Round 90 108 126 90 16)
 $e=New-Object Drawing.Drawing2D.GraphicsPath; $e.AddEllipse(182,164,20,20); Fill $g '#2FA874' $e
 $m=New-Object IO.MemoryStream; $b.Save($m,[Drawing.Imaging.ImageFormat]::Png); $images+=,$m.ToArray(); $g.Dispose();$b.Dispose() }
$f=[IO.File]::Create("$PSScriptRoot\..\src\DeskExtend\Assets\app.ico"); $w=New-Object IO.BinaryWriter $f
$w.Write([uint16]0);$w.Write([uint16]1);$w.Write([uint16]$sizes.Count); $o=6+16*$sizes.Count
for($i=0;$i -lt $sizes.Count;$i++){ $d=$sizes[$i]%256; $w.Write([byte]$d);$w.Write([byte]$d);$w.Write([uint16]0);$w.Write([uint16]1);$w.Write([uint16]32);$w.Write([uint32]$images[$i].Length);$w.Write([uint32]$o);$o+=$images[$i].Length }
$images | ForEach-Object { $w.Write([byte[]]$_) }; $w.Close()
