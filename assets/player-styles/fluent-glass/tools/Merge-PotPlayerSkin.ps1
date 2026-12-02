# Compose redistributable Fluent Glass artwork with the user's local Default.dsf.
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
Add-Type -AssemblyName System.Drawing

function Read-SkinText($Entry) {
    $reader = [IO.StreamReader]::new($Entry.Open(), [Text.UTF8Encoding]::new($false, $true), $true)
    try { $reader.ReadToEnd() } finally { $reader.Dispose() }
}

function Write-SkinText($Archive, [string]$Name, [string]$Text) {
    $writer = [IO.StreamWriter]::new($Archive.CreateEntry($Name).Open(), [Text.UTF8Encoding]::new($true))
    try { $writer.Write($Text) } finally { $writer.Dispose() }
}

function Write-SkinImage($Archive, [string]$Name, $Image, $Format) {
    $bytes = [IO.MemoryStream]::new()
    try {
        $Image.Save($bytes, $Format)
        $bytes.Position = 0
        $stream = $Archive.CreateEntry($Name).Open()
        try { $bytes.CopyTo($stream) } finally { $stream.Dispose() }
    } finally { $bytes.Dispose() }
}

function Write-SkinAtlas($Archive, $Entry, [string]$Overlay) {
    $stream = $Entry.Open()
    try {
        $native = [Drawing.Bitmap]::new($stream)
        try {
            $paint = [Drawing.Bitmap]::new($Overlay)
            try {
                $atlas = [Drawing.Bitmap]::new([Math]::Max($native.Width, $paint.Width),
                    [Math]::Max($native.Height, $paint.Height), [Drawing.Imaging.PixelFormat]::Format32bppArgb)
                try {
                    $drawing = [Drawing.Graphics]::FromImage($atlas)
                    try {
                        $drawing.CompositingMode = [Drawing.Drawing2D.CompositingMode]::SourceCopy
                        $drawing.DrawImageUnscaled($native, 0, 0)
                        $drawing.CompositingMode = [Drawing.Drawing2D.CompositingMode]::SourceOver
                        $drawing.DrawImageUnscaled($paint, 0, 0)
                    } finally { $drawing.Dispose() }
                    Write-SkinImage $Archive $Entry.FullName $atlas ([Drawing.Imaging.ImageFormat]::Png)
                } finally { $atlas.Dispose() }
            } finally { $paint.Dispose() }
        } finally { $native.Dispose() }
    } finally { $stream.Dispose() }
}

function Write-SkinScrollbar($Archive, $Entry) {
    $stream = $Entry.Open()
    try {
        $native = [Drawing.Bitmap]::new($stream)
        try {
            $bar = [Drawing.Bitmap]::new($native.Width, $native.Height, [Drawing.Imaging.PixelFormat]::Format24bppRgb)
            try {
                $dark = [Drawing.Color]::FromArgb(32,34,41)
                $medium = [Drawing.Color]::FromArgb(46,52,64)
                $light = [Drawing.Color]::FromArgb(77,88,106)
                $bright = [Drawing.Color]::FromArgb(149,173,195)
                for ($y = 0; $y -lt $native.Height; $y++) {
                    for ($x = 0; $x -lt $native.Width; $x++) {
                        $pixel = $native.GetPixel($x, $y)
                        $sum = [int]$pixel.R + $pixel.G + $pixel.B
                        $color = if ($sum -lt 120) { $dark } elseif ($sum -lt 270) { $medium }
                            elseif ($sum -lt 480) { $light } else { $bright }
                        $bar.SetPixel($x, $y, $color)
                    }
                }
                Write-SkinImage $Archive $Entry.FullName $bar ([Drawing.Imaging.ImageFormat]::Bmp)
            } finally { $bar.Dispose() }
        } finally { $native.Dispose() }
    } finally { $stream.Dispose() }
}

function Merge-PotPlayerSkin([string]$DefaultSkin, [string]$Source, [string]$Destination) {
    $overlay = Join-Path $Source 'overlay'
    $main = [IO.File]::ReadAllText((Join-Path $overlay 'FluentMain.xml'))
    $menus = [IO.File]::ReadAllText((Join-Path $overlay 'NativePopupMenus.xml'))
    $passthrough = @('Fluent.png','FluentControls.xml','FluentFooter.png','FluentMark.png',
        'FluentMarkSmall.png','FluentMiniMark.png','FluentOsc.xml','FluentPanelCards.png',
        'FluentPanels.png','FluentPanelSliders.png','FluentPlaylist.xml','FluentSearchField.png',
        'FluentSliders.png','FluentSurface.png','FluentTitle.png','AudioMini.xml','ChildSkin.xml')
    $inputSkin = [IO.Compression.ZipFile]::OpenRead($DefaultSkin)
    try {
        $outputSkin = [IO.Compression.ZipFile]::Open($Destination, [IO.Compression.ZipArchiveMode]::Create)
        try {
            foreach ($name in @('VideoSkin.xml','AudioSkin.xml','SubCommon.txt','Common.txt','Logo.txt','Main.png')) {
                if ($null -eq $inputSkin.GetEntry($name)) { throw "Default.dsf is missing $name." }
            }
            foreach ($entry in $inputSkin.Entries) {
                $name = $entry.FullName
                if ($name -in $passthrough) { continue }
                if ($name -in @('VideoSkin.xml','AudioSkin.xml')) {
                    $original = Read-SkinText $entry
                    $layout = [regex]::new('(?s)(#include<Common\.txt>\s*)#if<SkinType==Touch>.*?</MainSkinAreaOscInside>\s*#if<SkinType==Touch>.*?</MainSkinArea>')
                    if (!$layout.IsMatch($original)) { throw "Incompatible Default.dsf layout: $name." }
                    $replaced = $layout.Replace($original, [Text.RegularExpressions.MatchEvaluator]{
                        param($match)
                        $match.Groups[1].Value + "#include<FluentOsc.xml>`n" + $main
                    }, 1)
                    Write-SkinText $outputSkin $name $replaced
                } elseif ($name -eq 'SubCommon.txt') {
                    $style = (Read-SkinText $entry) -creplace '(?s)<ControlBoxSkinArea\b.*?</ControlBoxSkinArea>', '#include<FluentControls.xml>'
                    $style = $style -creplace '(?s)<PlaylistSkinArea\b.*?</PlaylistSkinArea>', '#include<FluentPlaylist.xml>'
                    Write-SkinText $outputSkin $name $style
                } elseif ($name -in @('Common.txt','Logo.txt')) {
                    $style = (Read-SkinText $entry) -creplace '<CustomPopupMenu(?:Def|Alt)\b[^>]*/>', ''
                    Write-SkinText $outputSkin $name ($style + "`n" + $menus)
                } elseif ($name -eq 'Main.png') {
                    Write-SkinAtlas $outputSkin $entry (Join-Path $overlay 'NativeAtlasOverlay.png')
                } elseif ($name -in @('ScrollBar.bmp','ScrollBarPL.bmp','ScrollBarCH.bmp','ScrollBarCH_Dark.bmp')) {
                    Write-SkinScrollbar $outputSkin $entry
                } else {
                    $stream = $entry.Open()
                    try {
                        $target = $outputSkin.CreateEntry($name).Open()
                        try { $stream.CopyTo($target) } finally { $target.Dispose() }
                    } finally { $stream.Dispose() }
                }
            }
            foreach ($name in $passthrough) {
                [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($outputSkin, (Join-Path $overlay $name), $name)
            }
            foreach ($license in @{
                'LICENSE_FLUENT_GLASS.txt' = 'LICENSE'
                'LICENSE_LUCIDE.txt' = 'assets/lucide/LICENSE'
                'THIRD_PARTY_NOTICES.md' = 'THIRD_PARTY_NOTICES.md'
            }.GetEnumerator()) {
                [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($outputSkin, (Join-Path $Source $license.Value), $license.Key)
            }
        } finally { $outputSkin.Dispose() }
    } finally { $inputSkin.Dispose() }
}
