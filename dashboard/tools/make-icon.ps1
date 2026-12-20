Add-Type -AssemblyName System.Drawing

$outDir = Join-Path $PSScriptRoot '..\Assets'
$outDir = [System.IO.Path]::GetFullPath($outDir)
New-Item -ItemType Directory -Force -Path $outDir | Out-Null
$outIco = Join-Path $outDir 'phonemic.ico'

function New-IconBitmap([int]$size) {
  $bmp = New-Object System.Drawing.Bitmap($size, $size)
  $g = [System.Drawing.Graphics]::FromImage($bmp)
  $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
  $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
  $g.Clear([System.Drawing.Color]::Transparent)

  $s = $size / 512.0

  # Rounded dark tile
  $tile = New-Object System.Drawing.RectangleF -ArgumentList @(0.0, 0.0, [float]$size, [float]$size)
  $tilePath = New-Object System.Drawing.Drawing2D.GraphicsPath
  $r = [Math]::Max(1, 112 * $s)
  $d = $r * 2
  $tilePath.AddArc(0, 0, $d, $d, 180, 90)
  $tilePath.AddArc($size - $d, 0, $d, $d, 270, 90)
  $tilePath.AddArc($size - $d, $size - $d, $d, $d, 0, 90)
  $tilePath.AddArc(0, $size - $d, $d, $d, 90, 90)
  $tilePath.CloseFigure()
  $dark = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 11, 15, 20))
  $g.FillPath($dark, $tilePath)

  # Accent gradient panel
  $inset = 16 * $s
  $innerSize = $size - 2 * $inset
  $innerPath = New-Object System.Drawing.Drawing2D.GraphicsPath
  $ir = [Math]::Max(1, 100 * $s)
  $id = $ir * 2
  $x = $inset; $y = $inset
  $innerPath.AddArc($x, $y, $id, $id, 180, 90)
  $innerPath.AddArc($x + $innerSize - $id, $y, $id, $id, 270, 90)
  $innerPath.AddArc($x + $innerSize - $id, $y + $innerSize - $id, $id, $id, 0, 90)
  $innerPath.AddArc($x, $y + $innerSize - $id, $id, $id, 90, 90)
  $innerPath.CloseFigure()
  $rect = New-Object System.Drawing.RectangleF -ArgumentList @([float]$inset, [float]$inset, [float]$innerSize, [float]$innerSize)
  $grad = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
    $rect,
    [System.Drawing.Color]::FromArgb(255, 61, 220, 151),
    [System.Drawing.Color]::FromArgb(255, 23, 143, 122),
    45.0)
  $g.FillPath($grad, $innerPath)

  # Subtle top shine
  $shineRect = New-Object System.Drawing.RectangleF -ArgumentList @([float]$inset, [float]$inset, [float]$innerSize, [float]($innerSize * 0.45))
  $shine = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
    $shineRect,
    [System.Drawing.Color]::FromArgb(55, 255, 255, 255),
    [System.Drawing.Color]::FromArgb(0, 255, 255, 255),
    90.0)
  $g.SetClip($innerPath)
  $g.FillRectangle($shine, $shineRect)
  $g.ResetClip()

  # Microphone capsule
  $ink = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 5, 37, 26))
  $mic = New-Object System.Drawing.Drawing2D.GraphicsPath
  $mx = 196 * $s; $my = 96 * $s; $mw = 120 * $s; $mh = 228 * $s
  $mr = 60 * $s
  $md = $mr * 2
  $mic.AddArc($mx, $my, $md, $md, 180, 90)
  $mic.AddArc($mx + $mw - $md, $my, $md, $md, 270, 90)
  $mic.AddArc($mx + $mw - $md, $my + $mh - $md, $md, $md, 0, 90)
  $mic.AddArc($mx, $my + $mh - $md, $md, $md, 90, 90)
  $mic.CloseFigure()
  $g.FillPath($ink, $mic)

  # Cradle arc + stand
  $penWidth = [Math]::Max(1.6, 30 * $s)
  $pen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(255, 5, 37, 26), $penWidth)
  $pen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
  $pen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
  $arcRect = New-Object System.Drawing.RectangleF -ArgumentList @([float](132 * $s), [float](126 * $s), [float](248 * $s), [float](248 * $s))
  $g.DrawArc($pen, $arcRect, 0, 180)
  $g.DrawLine($pen, [float](256 * $s), [float](374 * $s), [float](256 * $s), [float](430 * $s))
  $g.DrawLine($pen, [float](188 * $s), [float](430 * $s), [float](324 * $s), [float](430 * $s))

  $g.Dispose()
  return $bmp
}

$sizes = @(16, 24, 32, 48, 64, 128, 256)
$pngs = @()
foreach ($size in $sizes) {
  $bmp = New-IconBitmap $size
  $ms = New-Object System.IO.MemoryStream
  $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
  $pngs += ,@($size, $ms.ToArray())
  $bmp.Dispose()
}

$icoStream = New-Object System.IO.MemoryStream
$writer = New-Object System.IO.BinaryWriter($icoStream)
$writer.Write([UInt16]0)          # reserved
$writer.Write([UInt16]1)          # type: icon
$writer.Write([UInt16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
foreach ($entry in $pngs) {
  $size = [int]$entry[0]
  $bytes = [byte[]]$entry[1]
  $writer.Write([Byte]$(if ($size -ge 256) { 0 } else { $size }))
  $writer.Write([Byte]$(if ($size -ge 256) { 0 } else { $size }))
  $writer.Write([Byte]0)          # palette
  $writer.Write([Byte]0)          # reserved
  $writer.Write([UInt16]1)        # planes
  $writer.Write([UInt16]32)       # bit depth
  $writer.Write([UInt32]$bytes.Length)
  $writer.Write([UInt32]$offset)
  $offset += $bytes.Length
}
foreach ($entry in $pngs) { $writer.Write([byte[]]$entry[1]) }
$writer.Flush()
[System.IO.File]::WriteAllBytes($outIco, $icoStream.ToArray())
$writer.Dispose()

Write-Output "Wrote $outIco ($([Math]::Round((Get-Item $outIco).Length / 1KB, 1)) KB)"
