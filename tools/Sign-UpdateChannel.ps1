param(
    [Parameter(Mandatory)][ValidateSet('cs','rust')][string]$Product,
    [string]$Version, [string]$PackageDirectory, [string]$Output,
    [string]$KeyFile, [string]$PreviousCatalog,
    [switch]$Initialize,
    [switch]$CheckKey,
    [switch]$Legacy,
    [ValidateRange(1,180)][int]$ValidityDays=90
)
$ErrorActionPreference='Stop'
$useLegacy=$Legacy -or $Product -eq 'rust'
if($Initialize -and ($CheckKey -or $useLegacy)){
    throw 'Only a new v2 channel key can be initialized. The legacy channel requires the original key.'
}
if(!$KeyFile){
    $keyName=if($useLegacy){'channel-key.dpapi'}else{'channel-key-csharp-v2.dpapi'}
    $KeyFile=Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) ('JuboLivePublisher/'+$keyName)
}
if(!$Initialize -and ![IO.File]::Exists($KeyFile)){
    throw 'The protected signing key is unavailable. Restore the original key for this channel.'
}
if($Initialize -and (!$Output -or (Test-Path -LiteralPath $Output))){
    throw 'The public key must be exported to a new filename.'
}
Add-Type -AssemblyName System.Security
$entropy=[Text.Encoding]::UTF8.GetBytes('JuboLive.UpdateChannel.SigningKey.v1')
$scope=[Security.Cryptography.DataProtectionScope]::CurrentUser
$rsa=[Security.Cryptography.RSACryptoServiceProvider]::new(3072,[Security.Cryptography.CspParameters]::new(24))
$rsa.PersistKeyInCsp=$false
try {
    if ($Initialize -and !(Test-Path -LiteralPath $KeyFile)) {
        $dir=Split-Path -Parent $KeyFile
        [IO.Directory]::CreateDirectory($dir)|Out-Null
        $plain=[Text.Encoding]::UTF8.GetBytes($rsa.ToXmlString($true))
        try {$cipher=[Security.Cryptography.ProtectedData]::Protect($plain,$entropy,$scope)}
        finally {[Array]::Clear($plain,0,$plain.Length)}
        $f=[IO.File]::Open($KeyFile,'CreateNew','Write','None')
        try {$f.Write($cipher,0,$cipher.Length);$f.Flush($true)} finally {$f.Dispose()}
    }
    $plain=[Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($KeyFile),$entropy,$scope)
    try {$rsa.FromXmlString([Text.Encoding]::UTF8.GetString($plain))} finally {[Array]::Clear($plain,0,$plain.Length)}
    if ($Initialize) {
        $public=[Text.Encoding]::UTF8.GetBytes($rsa.ToXmlString($false))
        $f=[IO.File]::Open($Output,'CreateNew','Write','None')
        try{$f.Write($public,0,$public.Length);$f.Flush($true)}finally{$f.Dispose()}
        return
    }
    $keyName=if($useLegacy){'channel-key.xml'}else{'channel-key-cs-v2.xml'}
    $keyPath=Join-Path (Split-Path -Parent $PSScriptRoot) ('assets/updater/'+$keyName)
    if($rsa.ToXmlString($false) -cne ([IO.File]::ReadAllText($keyPath)).Trim()){
        throw 'The signing key does not match the client trust anchor for this channel.'
    }
    if($CheckKey){Write-Output 'The signing key matches the client trust anchor for this channel.';return}
    if ($Version -notmatch '^\d+\.\d+\.\d+$') {throw 'Expected a stable release version'}
    if(!$Output -or !$PackageDirectory){throw 'Specify the package directory and catalog output.'}
    $repo=Split-Path -Parent $PSScriptRoot
    if($Product -eq 'cs'){
        . (Join-Path $repo 'assets/updater/Core.ps1')
        $source=& git -C $repo rev-parse --verify HEAD
        if($LASTEXITCODE -ne 0 -or $source -cnotmatch '^[a-f0-9]{40}$'){throw 'Could not identify the release source commit.'}
    }
    $previous=$null
    if(!$useLegacy -and $PreviousCatalog){
        if((Get-Item -LiteralPath $PreviousCatalog).Length -gt 65536){throw 'The previous catalog is too large.'}
        $previous=Read-SignedCatalog ([IO.File]::ReadAllText($PreviousCatalog))
        if([version]$Version -lt [version]$previous.version){throw 'The release version precedes the last signed catalog.'}
    }
    $names=if($Product -eq 'cs'){@("jubo-live-$Version-win-x64-full.zip","jubo-live-$Version-win-x64-lite.zip")}else{@("jubo-live-rust-$Version-win-x64-lite.zip")}
    $assets=@(foreach($name in $names){
        $files=@(Get-ChildItem -LiteralPath $PackageDirectory -File -Recurse -Filter $name)
        if($files.Count -ne 1){throw "Expected exactly one $name"}
        $file=$files[0];$digest=(Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        $side=[IO.File]::ReadAllText($file.FullName+'.sha256').Trim()
        if($side -cne ($digest+'  '+$name)){throw "Checksum mismatch: $name"}
        if($Product -eq 'cs'){
            $variant=if($name.EndsWith('-full.zip')){'full'}else{'lite'}
            $stage=Join-Path ([IO.Path]::GetTempPath()) ('jubo-sign-'+[guid]::NewGuid().ToString('N'))
            try {
                $manifest=Expand-VerifiedPackage $file.FullName $stage @{size=$file.Length;sha256=$digest} $Version
                if($manifest.schema -cne 'livehub-release-manifest/1' -or $manifest.commit.full -cne $source -or
                    $manifest.buildId -match 'dirty|nogit' -or !([string]$manifest.buildId).Contains($source.Substring(0,12)) -or
                    $manifest.dirty -ne $false -or $manifest.tests.failed -ne 0 -or $manifest.buildExitCode -ne 0 -or
                    $manifest.credentials.mode -cne 'strip' -or !(Test-Path -LiteralPath (Join-Path $stage 'portable.marker') -PathType Leaf)){
                    throw 'The ZIP is not a verified public build of this Git checkout.'
                }
            }finally {
                if([IO.Directory]::Exists($stage)){[IO.Directory]::Delete($stage,$true)}
            }
        }
        [ordered]@{name=$name;sha256=$digest;size=$file.Length}
    })
    $catalog=[ordered]@{schema=1;product=$Product;version=$Version;assets=$assets}
    if(!$useLegacy){
        $clock=[DateTimeOffset]::UtcNow
        if($previous.sequence -and $clock -lt [DateTimeOffset]$previous.issuedAt){throw 'The publishing machine clock precedes the last signed catalog.'}
        if($previous -and $Version -ceq $previous.version){
            foreach($asset in $assets){
                $known=@($previous.assets|Where-Object name -CEQ $asset.name)[0]
                if($asset.sha256 -cne $known.sha256 -or $asset.size -ne $known.size){throw 'A catalog renewal cannot change existing release assets.'}
            }
        }
        $catalog.sequence=[Math]::Max($clock.ToUnixTimeMilliseconds(),([long]$previous.sequence+1L))
        $catalog.issuedAt=$clock.ToString('o')
        $catalog.expiresAt=$clock.AddDays($ValidityDays).ToString('o')
        $catalog.keyId=Get-UpdateKeyId $rsa
    }
    $json=$catalog|ConvertTo-Json -Compress -Depth 4
    $bytes=[Text.Encoding]::UTF8.GetBytes($json)
    $signature=$rsa.SignData($bytes,'SHA256')
    $record=[ordered]@{payload=[Convert]::ToBase64String($bytes);signature=[Convert]::ToBase64String($signature)}
    [IO.File]::WriteAllText($Output,($record|ConvertTo-Json -Compress),[Text.UTF8Encoding]::new($false))
} finally {$rsa.Dispose()}
