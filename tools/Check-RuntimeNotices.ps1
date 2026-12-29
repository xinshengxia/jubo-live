# Use the actual stable runtime selected by publish, not the SDK feature band.
param([Parameter(Mandatory)][string]$Runtime,[string]$SourceRoot=(Split-Path $PSScriptRoot))
$ErrorActionPreference='Stop'
if($Runtime -notmatch '^\d+\.\d+\.\d+$'){throw 'An official stable runtime is required.'}
$packages=if($env:NUGET_PACKAGES){$env:NUGET_PACKAGES}else{Join-Path $env:USERPROFILE '.nuget/packages'}
$source=Get-Content -LiteralPath "$SourceRoot/licenses/SOURCES.json" -Raw -Encoding utf8|ConvertFrom-Json
$rows=@($source.files|Where-Object { $_.path -like 'licenses/dotnet-*.txt' })
if ($rows.Count -ne 3) {throw 'Missing .NET redistribution records.'}
foreach ($record in $rows) {
    $id=$record.package
    if($id -notin 'microsoft.netcore.app.runtime.win-x64','microsoft.windowsdesktop.app.runtime.win-x64' -or
        $record.upstreamPath -notin 'LICENSE.TXT','LICENSE','THIRD-PARTY-NOTICES.TXT' -or $record.path -notmatch '^licenses/dotnet-[a-zA-Z-]+\.txt$') {throw 'Unknown runtime notice.'}
    $pack=Join-Path $packages "$id/$Runtime"
    $sourceHash=(Get-FileHash -LiteralPath (Join-Path $pack $record.upstreamPath)).Hash
    $packaged=(Get-FileHash -LiteralPath (Join-Path $SourceRoot $record.path)).Hash
    if ($sourceHash -ne $record.sha256 -or $sourceHash -ne $packaged) {
        throw "Upstream notices changed for $id. Verify and update the exact license snapshots before distribution."
    }
    [xml]$spec=[IO.File]::ReadAllText((Join-Path $pack "$id.nuspec"))
    if ($spec.package.metadata.license.InnerText -cne 'MIT' -or $spec.package.metadata.repository.commit -notmatch '^[a-f0-9]{40}$') {throw 'Review upstream license and repository revision.'}
}
Write-Output 'PASS: .NET runtime and Windows Desktop redistribution notices.'
