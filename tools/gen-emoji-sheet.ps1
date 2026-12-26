# Publish the pinned Noto Emoji atlas, or rebuild from the pinned original font.
# Offline rebuilds need a local Python interpreter with Pillow and RAQM support.
param(
    [string]$OutDir = (Split-Path -Parent $PSScriptRoot),
    [int]$Cell = 40,
    [int]$Columns = 48,
    [string]$Font,
    [string]$Python
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$record = (Get-Content -LiteralPath "$root/licenses/SOURCES.json" -Raw -Encoding UTF8 | ConvertFrom-Json).emojiAtlas
if ($Cell -ne 40 -or $Columns -ne 48) { throw 'The checked-in manifest uses 40 px tiles and 48 columns.' }
$map = Join-Path $root 'emoji-sheet.txt'
$image = Join-Path $root 'emoji-sheet.png'
if ((Get-FileHash -LiteralPath $map -Algorithm SHA256).Hash -ne $record.manifest_sha256) { throw 'Unexpected atlas map' }
[void][IO.Directory]::CreateDirectory([IO.Path]::GetFullPath($OutDir))
$output = Join-Path $OutDir 'emoji-sheet.png'
if ($Font) {
    if (!$Python -or ![IO.Path]::IsPathRooted($Python) -or !(Test-Path -LiteralPath $Python -PathType Leaf)) {
        throw 'Provide -Python with the full path of an interpreter with Pillow and RAQM.'
    }
    if ((Get-FileHash -LiteralPath $Font -Algorithm SHA256).Hash -ne $record.font_sha256) { throw 'Unexpected Noto Color Emoji font' }
    & $Python -B "$PSScriptRoot/generate_emoji_sheet.py" --font $Font --output $output
    if ($LASTEXITCODE) { throw 'Unable to build the emoji atlas' }
    if ((Get-FileHash -LiteralPath $output -Algorithm SHA256).Hash -ne $record.output_sha256) {
        Write-Warning 'Atlas bytes changed. Review glyphs, licenses and both recorded digests before release.'
    }
} else {
    if ((Get-FileHash -LiteralPath $image -Algorithm SHA256).Hash -ne $record.output_sha256) { throw 'Unexpected emoji atlas' }
    if ([IO.Path]::GetFullPath($output) -ne [IO.Path]::GetFullPath($image)) { Copy-Item -LiteralPath $image -Destination $output }
}
$target = Join-Path $OutDir 'emoji-sheet.txt'
if ([IO.Path]::GetFullPath($target) -ne [IO.Path]::GetFullPath($map)) { Copy-Item -LiteralPath $map -Destination $target }
