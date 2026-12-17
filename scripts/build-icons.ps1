#requires -Version 7.0
# Export the approved transparent master to the Windows multi-resolution icon format.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Add-Type -AssemblyName System.Drawing
$root = Join-Path $PSScriptRoot '../assets/tieu-2'
$bitmap = [Drawing.Bitmap]::FromFile((Join-Path $root 'master.png'))
$images = [ordered]@{}
try {
  if ($bitmap.Width -ne $bitmap.Height -or $bitmap.GetPixel(0,0).A -ne 0) {
    throw 'Expected a square transparent master icon.'
  }
  foreach ($size in 16,20,24,32,40,48,64,96,128,256) {
    $image = [Drawing.Bitmap]::new($size, $size, [Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $canvas = [Drawing.Graphics]::FromImage($image)
    $stream = [IO.MemoryStream]::new()
    try {
      $canvas.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
      $canvas.PixelOffsetMode = [Drawing.Drawing2D.PixelOffsetMode]::HighQuality
      $canvas.CompositingQuality = [Drawing.Drawing2D.CompositingQuality]::HighQuality
      $canvas.CompositingMode = [Drawing.Drawing2D.CompositingMode]::SourceCopy
      $canvas.DrawImage($bitmap, 0, 0, $size, $size)
      $image.Save($stream, [Drawing.Imaging.ImageFormat]::Png)
      $bytes = $stream.ToArray()
      $images["$size"] = $bytes
      if ($size -in 16,32,64,256) {
        [IO.File]::WriteAllBytes((Join-Path $root "icon-$size.png"), $bytes)
      }
    } finally {
      $canvas.Dispose()
      $image.Dispose()
      $stream.Dispose()
    }
  }
} finally { $bitmap.Dispose() }

$output = [IO.MemoryStream]::new()
$writer = [IO.BinaryWriter]::new($output)
try {
  $writer.Write([uint16]0)
  $writer.Write([uint16]1)
  $writer.Write([uint16]$images.Count)
  $offset = 6 + 16 * $images.Count
  foreach ($key in $images.Keys) {
    $edge = [byte]([int]$key % 256)
    $writer.Write($edge)
    $writer.Write($edge)
    $writer.Write([uint16]0)
    $writer.Write([uint16]1)
    $writer.Write([uint16]32)
    $writer.Write([uint32]$images[$key].Length)
    $writer.Write([uint32]$offset)
    $offset += $images[$key].Length
  }
  foreach ($bytes in $images.Values) { $writer.Write([byte[]]$bytes) }
  [IO.File]::WriteAllBytes((Join-Path $root 'tieu.ico'), $output.ToArray())
} finally {
  $writer.Dispose()
  $output.Dispose()
}
