# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

function New-IconBitmap($svg, [int]$size) {
    $bitmap = [Drawing.Bitmap]::new($size, $size)
    $graphics = [Drawing.Graphics]::FromImage($bitmap)
    try {
        $graphics.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::AntiAlias
        $graphics.PixelOffsetMode = [Drawing.Drawing2D.PixelOffsetMode]::Half
        $graphics.ScaleTransform($size / 64.0, $size / 64.0)
        $zipper = $svg.SelectSingleNode("//*[local-name()='g' and @id='zipper-$size']")
        $shapes = foreach ($element in $svg.DocumentElement.ChildNodes) {
            if ($element.LocalName -ne 'g') { $element }
            elseif ($element.id -eq 'zipper' -and -not $zipper) { $element.ChildNodes }
        }
        if ($zipper) { $shapes += @($zipper.ChildNodes) }
        foreach ($shape in $shapes) {
            if ($zipper -and $shape.ParentNode -eq $zipper) {
                $graphics.ResetTransform()
                $graphics.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::None
            }
            $brush = [Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml($shape.fill))
            try {
                switch ($shape.LocalName) {
                    'polygon' {
                        [Drawing.PointF[]]$points = foreach ($pair in $shape.points.Split(' ')) {
                            $x, $y = $pair.Split(',')
                            [Drawing.PointF]::new([single]$x, [single]$y)
                        }
                        $graphics.FillPolygon($brush, $points)
                    }
                    'rect' {
                        $x = [single]$shape.x
                        $y = [single]$shape.y
                        $w = [single]$shape.width
                        $h = [single]$shape.height
                        $d = 2 * [single]$shape.rx
                        if ($d -eq 0) {
                            $graphics.FillRectangle($brush, $x, $y, $w, $h)
                        } else {
                            $path = [Drawing.Drawing2D.GraphicsPath]::new()
                            try {
                                $path.AddArc($x, $y, $d, $d, 180, 90)
                                $path.AddArc(($x + $w - $d), $y, $d, $d, 270, 90)
                                $path.AddArc(($x + $w - $d), ($y + $h - $d), $d, $d, 0, 90)
                                $path.AddArc($x, ($y + $h - $d), $d, $d, 90, 90)
                                $path.CloseFigure()
                                $graphics.FillPath($brush, $path)
                            } finally { $path.Dispose() }
                        }
                    }
                    default { throw "Unsupported SVG element: $($shape.LocalName)" }
                }
            } finally { $brush.Dispose() }
        }
        return $bitmap
    } catch {
        $bitmap.Dispose()
        throw
    } finally { $graphics.Dispose() }
}

function Write-Icon([string]$directory, [string]$destination, [int[]]$sizes) {
    $writer = [IO.BinaryWriter]::new([IO.File]::Create($destination))
    try {
        $writer.Write([uint16]0)
        $writer.Write([uint16]1)
        $writer.Write([uint16]$sizes.Count)
        $offset = 6 + 16 * $sizes.Count
        $frames = foreach ($size in $sizes) {
            $bytes = [IO.File]::ReadAllBytes((Join-Path $directory "$size.png"))
            $writer.Write([byte]($size % 256))
            $writer.Write([byte]($size % 256))
            $writer.Write([uint16]0)
            $writer.Write([uint16]1)
            $writer.Write([uint16]32)
            $writer.Write([uint32]$bytes.Length)
            $writer.Write([uint32]$offset)
            $offset += $bytes.Length
            ,$bytes
        }
        foreach ($frame in $frames) { $writer.Write([byte[]]$frame) }
    } finally { $writer.Dispose() }
}

$sizes = 16, 20, 24, 32, 48, 64, 128, 256
$variants = 'A-V1', 'A-V2'
foreach ($variant in $variants) {
    [xml]$svg = Get-Content -Raw (Join-Path $PSScriptRoot "$variant.svg")
    $directory = Join-Path $PSScriptRoot $variant
    New-Item -ItemType Directory -Force $directory | Out-Null
    foreach ($size in $sizes) {
        $bitmap = New-IconBitmap $svg $size
        try { $bitmap.Save((Join-Path $directory "$size.png"), [Drawing.Imaging.ImageFormat]::Png) }
        finally { $bitmap.Dispose() }
    }
    Write-Icon $directory (Join-Path $PSScriptRoot "$variant.ico") $sizes
}

$preview = [Drawing.Bitmap]::new(440, 480)
$canvas = [Drawing.Graphics]::FromImage($preview)
$label = [Drawing.Font]::new('Microsoft YaHei UI', 16, [Drawing.FontStyle]::Bold, [Drawing.GraphicsUnit]::Pixel)
$caption = [Drawing.Font]::new([Drawing.FontFamily]::GenericSansSerif, 11, [Drawing.FontStyle]::Regular, [Drawing.GraphicsUnit]::Pixel)
$center = [Drawing.StringFormat]::new()
$center.Alignment = [Drawing.StringAlignment]::Center
try {
    $canvas.Clear([Drawing.ColorTranslator]::FromHtml('#F3F6F8'))
    $dark = [Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml('#20272C'))
    try { $canvas.FillRectangle($dark, 0, 240, 440, 240) }
    finally { $dark.Dispose() }
    $canvas.TextRenderingHint = [Drawing.Text.TextRenderingHint]::AntiAliasGridFit
    foreach ($row in 0, 1) {
        $top = $row * 240
        $ink = if ($row) { [Drawing.Brushes]::WhiteSmoke } else { [Drawing.Brushes]::DarkSlateGray }
        for ($column = 0; $column -lt $variants.Count; $column++) {
            $variant = $variants[$column]
            $mid = 110 + 220 * $column
            $canvas.DrawString($variant.Substring(2), $label, $ink, [Drawing.PointF]::new($mid, ($top + 8)), $center)
            $offsets = @{128 = 0; 16 = -52; 32 = 0; 48 = 52}
            foreach ($size in 128, 16, 32, 48) {
                $x = $mid + $offsets[$size]
                $y = if ($size -eq 128) { $top + 30 } else { $top + 211 - $size }
                $file = Join-Path (Join-Path $PSScriptRoot $variant) "$size.png"
                $icon = [Drawing.Image]::FromFile($file)
                try { $canvas.DrawImageUnscaled($icon, ($x - $size / 2), $y) }
                finally { $icon.Dispose() }
                if ($size -ne 128) {
                    $canvas.DrawString("$size", $caption, $ink, [Drawing.PointF]::new($x, ($top + 216)), $center)
                }
            }
        }
    }
    $preview.Save((Join-Path $PSScriptRoot 'preview.png'), [Drawing.Imaging.ImageFormat]::Png)
} finally {
    $center.Dispose()
    $caption.Dispose()
    $label.Dispose()
    $canvas.Dispose()
    $preview.Dispose()
}
