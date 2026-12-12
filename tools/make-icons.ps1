<#
.SYNOPSIS
    Renders Assets\copy-check.svg into the tray icons Assets\tray.ico and Assets\tray-dark.ico.

.DESCRIPTION
    Run this after changing the SVG. tray.ico has black lines for a light taskbar; tray-dark.ico has
    white lines for a dark taskbar. Each file holds one image per tray size, from 16 px (100 % display
    scale) to 64 px.

    A tray icon is too small to scale the drawing freely: a line that covers 1.6 pixels turns grey and
    soft. So each size is fitted to its pixel grid. The straight horizontal and vertical edges of the
    drawing move to pixel boundaries, every line and gap gets a whole number of pixels, and the rest
    of the drawing is stretched between them.

    The script reads only what the icon uses: <rect> and <path> with fill, stroke, stroke-width,
    stroke-linecap and stroke-linejoin. It needs PowerShell 7 on Windows and nothing else.

.PARAMETER PreviewFolder
    Also writes each rendered size as a PNG into this folder.

.PARAMETER DocsFolder
    Instead of the tray icons, writes the icon for documentation into this folder: icon.svg and
    icon-<size>.png with black lines for light backgrounds, icon-dark.svg and icon-dark-<size>.png with
    white lines for dark ones, at 256, 512 and 1024 px. Also app-icon-256.png: app.ico, the icon of the
    exe and the windows, at the one size it has. Nothing else is changed.

.EXAMPLE
    tools\make-icons.ps1 -DocsFolder docs\icons
#>
param([string]$PreviewFolder, [string]$DocsFolder)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore, WindowsBase

$assets = Join-Path (Split-Path $PSScriptRoot -Parent) 'Assets'
$sizes = 16, 20, 24, 32, 40, 48, 64

# Line and check-mark colours per taskbar. The green is lighter on the dark taskbar to keep its contrast.
$variants = @(
    @{ File = 'tray.ico';      Docs = 'icon';      Colors = @{} }
    @{ File = 'tray-dark.ico'; Docs = 'icon-dark'; Colors = @{ '#000000' = '#FFFFFF'; '#16A34A' = '#3CCB6C' } }
)

# In SVG units. A straight edge shorter than this is part of a curve and is not fitted.
$minEdge = 20
# The distance between two fitted edges is a line or a gap up to this size, and open space above it.
$maxLine = 36
# In pixels. A stroked path, here the check mark, is never thinner than this. Its slanted lines can't be
# fitted to the grid, so at 16 px they would otherwise fade.
$minStroke = 1.8

function Get-Number($node, [string]$name, [double]$default = 0) {
    $text = $node.GetAttribute($name)
    if ($text) { return [double]::Parse($text, [Globalization.CultureInfo]::InvariantCulture) }
    return $default
}

function Get-Rounded([double]$value) { [int][Math]::Round($value, [MidpointRounding]::AwayFromZero) }

# The corner points of a flattened geometry, one list per closed figure.
function Get-Figures($geometry) {
    foreach ($figure in $geometry.GetFlattenedPathGeometry(0.02, 'Absolute').Figures) {
        $points = [Collections.Generic.List[Windows.Point]]::new()
        $points.Add($figure.StartPoint)
        foreach ($segment in $figure.Segments) {
            if ($segment -is [Windows.Media.PolyLineSegment]) { $points.AddRange($segment.Points) }
            elseif ($segment -is [Windows.Media.LineSegment]) { $points.Add($segment.Point) }
        }
        , $points
    }
}

# The drawing as filled shapes in SVG units. A stroked line becomes the outline of that line.
function Get-Shapes([xml]$svg, [double]$scale) {
    foreach ($node in $svg.DocumentElement.ChildNodes) {
        if ($node.NodeType -ne 'Element') { continue }
        switch ($node.LocalName) {
            'rect' {
                $rect = [Windows.Rect]::new((Get-Number $node x), (Get-Number $node y), (Get-Number $node width), (Get-Number $node height))
                $radius = Get-Number $node rx
                $geometry = [Windows.Media.RectangleGeometry]::new($rect, $radius, $radius)
            }
            'path' { $geometry = [Windows.Media.Geometry]::Parse($node.GetAttribute('d')) }
            default { continue }
        }

        $fill = $node.GetAttribute('fill')
        if ($fill -and $fill -ne 'none') { @{ Color = $fill; Figures = @(Get-Figures $geometry) } }

        $stroke = $node.GetAttribute('stroke')
        if ($stroke -and $stroke -ne 'none') {
            $width = Get-Number $node 'stroke-width' 1
            if ($node.LocalName -eq 'path') { $width = [Math]::Max($width, $minStroke / $scale) }
            $pen = [Windows.Media.Pen]::new([Windows.Media.Brushes]::Black, $width)
            if ($node.GetAttribute('stroke-linecap') -eq 'round') { $pen.StartLineCap = $pen.EndLineCap = 'Round' }
            if ($node.GetAttribute('stroke-linejoin') -eq 'round') { $pen.LineJoin = 'Round' }
            $outline = $geometry.GetWidenedPathGeometry($pen).GetOutlinedPathGeometry()
            @{ Color = $stroke; Figures = @(Get-Figures $outline) }
        }
    }
}

# The positions of the long straight edges along one axis: vertical edges for X, horizontal ones for Y.
function Get-Edges($shapes, [string]$axis) {
    $other = if ($axis -eq 'X') { 'Y' } else { 'X' }
    $found = [Collections.Generic.SortedSet[double]]::new()
    foreach ($shape in $shapes) {
        foreach ($points in $shape.Figures) {
            for ($i = 0; $i -lt $points.Count; $i++) {
                $a = $points[$i]; $b = $points[($i + 1) % $points.Count]
                if ([Math]::Abs($a.$axis - $b.$axis) -lt 0.001 -and [Math]::Abs($a.$other - $b.$other) -ge $minEdge) {
                    [void]$found.Add([Math]::Round($a.$axis, 2))
                }
            }
        }
    }
    , [double[]]@($found)
}

# Gives every edge a pixel boundary. Lines and gaps are rounded to whole pixels, at least one; the open
# spaces share what is left, so that the drawing keeps its size and stays centred on its place.
function Get-Fit([double[]]$edges, [double]$scale, [int]$size) {
    if ($edges.Count -lt 2) { return @{ Edges = [double[]]@(0, 1); Pixels = [double[]]@(0, $scale) } }

    $extent = ($edges[-1] - $edges[0]) * $scale
    $total = Get-Rounded $extent
    $widths = [int[]]::new($edges.Count - 1)
    $open = 0.0
    for ($i = 0; $i -lt $widths.Count; $i++) {
        $span = $edges[$i + 1] - $edges[$i]
        if ($span -le $maxLine) { $widths[$i] = [Math]::Max(1, (Get-Rounded ($span * $scale))); $total -= $widths[$i] }
        else { $open += $span }
    }
    $done = 0.0; $given = 0
    for ($i = 0; $i -lt $widths.Count; $i++) {
        $span = $edges[$i + 1] - $edges[$i]
        if ($span -le $maxLine) { continue }
        $done += $span
        $upTo = Get-Rounded ($total * $done / $open)
        $widths[$i] = [Math]::Max(1, $upTo - $given); $given = $upTo
    }

    $fitted = ($widths | Measure-Object -Sum).Sum
    $start = Get-Rounded ($edges[0] * $scale + ($extent - $fitted) / 2)
    $start = [Math]::Max(0, [Math]::Min($size - $fitted, $start))
    $pixels = [double[]]::new($edges.Count)
    $pixels[0] = $start
    for ($i = 0; $i -lt $widths.Count; $i++) { $pixels[$i + 1] = $pixels[$i] + $widths[$i] }
    return @{ Edges = $edges; Pixels = $pixels }
}

# Maps a coordinate to pixels: linear between the two fitted edges around it, plain scaling outside them.
function Get-Pixel([double]$value, $fit, [double]$scale) {
    $edges = $fit.Edges; $pixels = $fit.Pixels; $last = $edges.Count - 1
    if ($value -le $edges[0]) { return $pixels[0] + ($value - $edges[0]) * $scale }
    if ($value -ge $edges[$last]) { return $pixels[$last] + ($value - $edges[$last]) * $scale }
    $i = 0
    while ($value -gt $edges[$i + 1]) { $i++ }
    return $pixels[$i] + ($value - $edges[$i]) * ($pixels[$i + 1] - $pixels[$i]) / ($edges[$i + 1] - $edges[$i])
}

# Draws the shapes at one size and returns the pixels as BGRA with straight alpha, top row first.
function Get-Pixels([xml]$svg, [double]$viewSize, [int]$size, [hashtable]$colors, [string]$previewName) {
    $scale = $size / $viewSize
    $shapes = @(Get-Shapes $svg $scale)
    $fitX = Get-Fit (Get-Edges $shapes 'X') $scale $size
    $fitY = Get-Fit (Get-Edges $shapes 'Y') $scale $size

    $visual = [Windows.Media.DrawingVisual]::new()
    $dc = $visual.RenderOpen()
    foreach ($shape in $shapes) {
        $geometry = [Windows.Media.StreamGeometry]::new()
        $geometry.FillRule = 'Nonzero'
        $context = $geometry.Open()
        foreach ($points in $shape.Figures) {
            $fitted = foreach ($point in $points) {
                [Windows.Point]::new((Get-Pixel $point.X $fitX $scale), (Get-Pixel $point.Y $fitY $scale))
            }
            $context.BeginFigure($fitted[0], $true, $true)
            $context.PolyLineTo([Windows.Point[]]$fitted[1..($fitted.Count - 1)], $false, $false)
        }
        $context.Close()

        $color = if ($colors.ContainsKey($shape.Color)) { $colors[$shape.Color] } else { $shape.Color }
        $brush = [Windows.Media.SolidColorBrush]::new([Windows.Media.ColorConverter]::ConvertFromString($color))
        $dc.DrawGeometry($brush, $null, $geometry)
    }
    $dc.Close()

    $bitmap = [Windows.Media.Imaging.RenderTargetBitmap]::new($size, $size, 96, 96, [Windows.Media.PixelFormats]::Pbgra32)
    $bitmap.Render($visual)
    $straight = [Windows.Media.Imaging.FormatConvertedBitmap]::new($bitmap, [Windows.Media.PixelFormats]::Bgra32, $null, 0)
    $pixels = [byte[]]::new($size * $size * 4)
    $straight.CopyPixels($pixels, $size * 4, 0)

    if ($PreviewFolder) {
        $encoder = [Windows.Media.Imaging.PngBitmapEncoder]::new()
        $encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($straight))
        $stream = [IO.File]::Create((Join-Path $PreviewFolder "$previewName-$size.png"))
        try { $encoder.Save($stream) } finally { $stream.Dispose() }
    }
    return , $pixels
}

# One ICO image: a 32-bit bitmap (bottom row first, height doubled in the header) and an empty mask.
function Get-IconImage([byte[]]$pixels, [int]$size) {
    $stream = [IO.MemoryStream]::new()
    $writer = [IO.BinaryWriter]::new($stream)
    $writer.Write([uint32]40); $writer.Write([int32]$size); $writer.Write([int32]($size * 2))
    $writer.Write([uint16]1); $writer.Write([uint16]32)
    $writer.Write([uint32]0); $writer.Write([uint32]0); $writer.Write([int32]0); $writer.Write([int32]0)
    $writer.Write([uint32]0); $writer.Write([uint32]0)
    for ($row = $size - 1; $row -ge 0; $row--) { $writer.Write($pixels, $row * $size * 4, $size * 4) }
    $maskRow = [int][Math]::Ceiling($size / 32) * 4
    $writer.Write([byte[]]::new($maskRow * $size))
    $writer.Flush()
    return , $stream.ToArray()
}

[xml]$svg = Get-Content (Join-Path $assets 'copy-check.svg') -Raw
$viewBox = $svg.DocumentElement.GetAttribute('viewBox') -split '\s+' | ForEach-Object { [double]$_ }
if ($viewBox[0] -ne 0 -or $viewBox[1] -ne 0 -or $viewBox[2] -ne $viewBox[3]) { throw 'The viewBox must be square and start at 0 0.' }
if ($PreviewFolder) { New-Item -ItemType Directory -Force $PreviewFolder | Out-Null }

if ($DocsFolder) {
    New-Item -ItemType Directory -Force $DocsFolder | Out-Null
    $PreviewFolder = $DocsFolder # Get-Pixels writes each size there as <name>-<size>.png
    $svgText = Get-Content (Join-Path $assets 'copy-check.svg') -Raw
    foreach ($variant in $variants) {
        foreach ($size in 256, 512, 1024) { [void](Get-Pixels $svg $viewBox[2] $size $variant.Colors $variant.Docs) }
        $text = $svgText
        foreach ($entry in $variant.Colors.GetEnumerator()) { $text = $text.Replace("`"$($entry.Key)`"", "`"$($entry.Value)`"") }
        [IO.File]::WriteAllText((Join-Path $DocsFolder "$($variant.Docs).svg"), $text, [Text.UTF8Encoding]::new($false))
    }

    # app.ico holds one 256 px image. Its transparency is in the icon's mask, which System.Drawing applies.
    Add-Type -AssemblyName System.Drawing
    $icon = [Drawing.Icon]::new((Join-Path (Split-Path $assets -Parent) 'app.ico'), 256, 256)
    $bitmap = $icon.ToBitmap()
    try { $bitmap.Save((Join-Path $DocsFolder 'app-icon-256.png'), [Drawing.Imaging.ImageFormat]::Png) }
    finally { $bitmap.Dispose(); $icon.Dispose() }

    Get-ChildItem $DocsFolder | ForEach-Object { "$($_.Name): $($_.Length) bytes" }
    return
}

foreach ($variant in $variants) {
    $name = [IO.Path]::GetFileNameWithoutExtension($variant.File)
    $images = foreach ($size in $sizes) { , (Get-IconImage (Get-Pixels $svg $viewBox[2] $size $variant.Colors $name) $size) }

    $target = Join-Path $assets $variant.File
    $writer = [IO.BinaryWriter]::new([IO.File]::Create($target))
    try {
        $writer.Write([uint16]0); $writer.Write([uint16]1); $writer.Write([uint16]$sizes.Count)
        $offset = 6 + 16 * $sizes.Count
        for ($i = 0; $i -lt $sizes.Count; $i++) {
            $writer.Write([byte]$sizes[$i]); $writer.Write([byte]$sizes[$i]); $writer.Write([byte]0); $writer.Write([byte]0)
            $writer.Write([uint16]1); $writer.Write([uint16]32)
            $writer.Write([uint32]$images[$i].Length); $writer.Write([uint32]$offset)
            $offset += $images[$i].Length
        }
        foreach ($image in $images) { $writer.Write($image) }
    }
    finally { $writer.Dispose() }
    "$($variant.File): $($sizes -join ', ') px, $((Get-Item $target).Length) bytes"
}
