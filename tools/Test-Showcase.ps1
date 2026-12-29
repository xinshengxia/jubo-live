# Compare the unchanged native screenshots with the source revision that
# was reviewed. Pure backend releases do not require a new photo.
[CmdletBinding()]
param([string]$PackageRoot, [string]$OtherRepo)
$ErrorActionPreference='Stop'
$root=Split-Path -Parent $PSScriptRoot
$rust=Test-Path -LiteralPath (Join-Path $root 'Cargo.toml')
$edition=if ($rust){'Rust'}else{'C#'}
$version=if($rust){[regex]::Match([IO.File]::ReadAllText("$root/Cargo.toml"),'(?m)^version\s*=\s*"([^"]+)"').Groups[1].Value}else{[IO.File]::ReadAllText("$root/VERSION").Trim()}
$expected="聚播（Jubo Live） · $edition 版"
$show="$root/docs/showcase"
$record=Get-Content -LiteralPath "$show/review.json" -Raw -Encoding UTF8 | ConvertFrom-Json
if($record.title -cne $expected -or [version]$record.capturedVersion -gt [version]$version -or $record.timingMs.Count -ne 4){throw 'Invalid showcase review.'}
function Get-TextDigest([string]$file){
    $bytes=[Text.Encoding]::UTF8.GetBytes([IO.File]::ReadAllText($file).Replace([string][char]13,''))
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant()
}
function Assert-LocalLinks([string]$base,[string]$doc){
    $file=Join-Path $base $doc
    $text=[IO.File]::ReadAllText($file)
    foreach($match in [regex]::Matches($text,'\]\(([^)\s]+)|(?:src|srcset|href)="([^"]+)"')){
        $ref=($match.Groups[1].Value+$match.Groups[2].Value).Split('#')[0]
        if(!$ref -or $ref -match '^https://'){continue}
        $full=[IO.Path]::GetFullPath([uri]::UnescapeDataString($ref),(Split-Path -Parent $file))
        $rel=[IO.Path]::GetRelativePath($base,$full)
        if($rel.StartsWith('..') -or [IO.Path]::IsPathRooted($rel) -or !(Test-Path -LiteralPath $full)){throw "Missing or outside relative link in $doc"}
    }
}
foreach($source in $record.reviewedInputs.PSObject.Properties) {
    if ($source.Name -notmatch '^(src/|tests/fixtures/)[a-zA-Z0-9_./-]+$' -or $source.Name.Contains('..')){throw 'Unexpected showcase input.'}
    if ((Get-TextDigest (Join-Path $root $source.Name)) -ne $source.Value){
        throw "Review the screenshots or shared examples after editing $($source.Name). Update the reviewed digest only after verification."
    }
}
$examples=@('tests/fixtures/player-parity.txt','tests/fixtures/transfer-v1.json')
foreach($example in $examples){
    $digest=Get-TextDigest (Join-Path $root $example)
    if($record.reviewedInputs.$example -ne $digest){throw 'Missing shared example.'}
    if($OtherRepo -and $digest -ne (Get-TextDigest (Join-Path $OtherRepo $example))){throw 'Different cross-edition examples.'}
}
if ($rust) {
    $cap=Get-Content -LiteralPath "$root/docs/capabilities.json" -Raw -Encoding UTF8|ConvertFrom-Json
    if($cap.version -cne $version -or $cap.product -cne '聚播（Jubo Live）'){throw 'Capability metadata does not match the build.'}
}
function Get-UInt32BE([byte[]]$bytes,[int]$pos){
    return [uint32]$bytes[$pos]*16777216 + [uint32]$bytes[$pos+1]*65536 + [uint32]$bytes[$pos+2]*256 + $bytes[$pos+3]
}
foreach ($image in 'dark.png','light.png','tour.png'){
    $path=Join-Path $show $image
    if((Get-FileHash -LiteralPath $path).Hash -ne $record.assets.$image){throw "Unreviewed showcase image: $image"}
    $raw=[IO.File]::ReadAllBytes($path)
    if([Convert]::ToHexString($raw,0,8) -ne '89504E470D0A1A0A' -or (Get-UInt32BE $raw 16) -ne $record.width -or (Get-UInt32BE $raw 20) -ne $record.height){throw 'Showcase PNG format or dimensions changed.'}
    $frames=0; $control=0
    for($offset=8;$offset -lt $raw.Length;){
        $length=Get-UInt32BE $raw $offset
        if($offset+12+$length -gt $raw.Length){throw 'Incomplete PNG chunk.'}
        $type=[Text.Encoding]::ASCII.GetString($raw,$offset+4,4)
        if($type -in @('iTXt','tEXt','zTXt','eXIf')){throw 'Review and remove text or EXIF before sharing images.'}
        if($type -eq 'acTL'){$control=Get-UInt32BE $raw ($offset+8)}
        if($type -eq 'fcTL'){
            $num=[int]$raw[$offset+28]*256+$raw[$offset+29]; $den=[int]$raw[$offset+30]*256+$raw[$offset+31]
            if(!$den -or 1000*$num/$den -ne $record.timingMs[$frames]){throw 'Tour duration mismatch.'}
            $frames++
        }
        $offset+=12+$length
    }
    $want=if($image -eq 'tour.png'){4}else{0}
    if($frames -ne $want -or $control -ne $want){throw 'Unexpected number of frames.'}
}
if(($record.timingMs|Measure-Object -Sum).Sum -ne 9000){throw 'Update the 9-second tour description.'}
function Assert-ReadmeExamples([string]$base) {
    $text=[IO.File]::ReadAllText((Join-Path $base 'README.md'))
    if($text -match '\\n(?=-\s|\.[\\]|\\n|#\s)'){throw 'README contains a literal newline escape.'}
    $exe=if($rust){'live-hub-rust.exe'}else{'看直播.exe'}
    $lines=$text -split '\r?\n'
    foreach($option in '--version','--check-update','--update','--update-mpv'){
        $example=".\$exe $option | Out-Host"
        if($example -cnotin $lines){throw "README needs a copyable command on its own line for $option."}
    }
}
Assert-ReadmeExamples $root
$readme=[IO.File]::ReadAllText("$root/README.md")
if(!$readme.Contains("# $expected") -or !$readme.Contains('9 秒') -or !$readme.Contains('docs/showcase/tour.png')){throw 'README product or tour mismatch.'}
foreach ($doc in @('README.md','docs/editions.md','docs/tour.md','docs/releases.md',"docs/release-notes-$version.md")){
    Assert-LocalLinks $root $doc
}
if($rust){Assert-LocalLinks $root 'docs/getting-started.md'}else{Assert-LocalLinks $root '使用说明.md'}
if ($PackageRoot) {
    $pkg=(Resolve-Path -LiteralPath $PackageRoot).Path
    if ($rust){
        Assert-ReadmeExamples $pkg
        foreach($doc in 'README.md','docs/editions.md','docs/tour.md','docs/getting-started.md','docs/validation.md'){Assert-LocalLinks $pkg $doc}
        foreach($image in 'dark.png','light.png','tour.png'){
            if((Get-FileHash -LiteralPath "$pkg/docs/showcase/$image").Hash -ne $record.assets.$image){throw 'Stale packaged screenshot.'}
        }
    }else{Assert-LocalLinks $pkg '使用说明.md'}
}
Write-Output "$edition $version presentation, links and examples verified."
