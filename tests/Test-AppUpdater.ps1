param([Parameter(Mandatory)][string]$Workspace,[string]$Source)
if(!$Source){$Source=Split-Path -Parent $PSScriptRoot}
$ErrorActionPreference='Stop'
if(Test-Path -LiteralPath $Workspace){throw 'New fixture directory required'}
[IO.Directory]::CreateDirectory($Workspace)|Out-Null
$Product='cs';$variant='lite';$devLayout=$false;$exeName='看直播.exe'
$code=Join-Path $Workspace 'code'
Copy-Item -LiteralPath (Join-Path $Source 'assets/updater') -Destination $code -Recurse
. (Join-Path $code 'Core.ps1')
. (Join-Path $code 'Install.ps1')
Add-Type -AssemblyName System.IO.Compression.FileSystem
& {
    $localCatalog=Join-Path $Workspace 'test-size.json'
    [IO.File]::WriteAllBytes($localCatalog,(New-Object byte[] 65537))
    $rejected=$false
    try { Read-OfflineUpdateCatalog $localCatalog } catch { $rejected=$_.Exception.Message -match '签名清单过大' }
    if(!$rejected){throw 'Oversized local catalog accepted'}
    [IO.File]::WriteAllText($localCatalog,'{}',[Text.Encoding]::UTF8)
    if((Read-OfflineUpdateCatalog $localCatalog) -cne '{}'){throw 'Local catalog with UTF-8 BOM not readable'}
}
# The catalog may have advanced while the confirmation dialog was open.
& {
    function Get-Catalog { [pscustomobject]@{version='2.0.1'} }
    $expected=$env:JUBO_UPDATE_EXPECTED_VERSION
    $offline=$env:JUBO_UPDATE_OFFLINE_CATALOG
    try {
        $currentVersion='1.0.0'
        $env:JUBO_UPDATE_OFFLINE_CATALOG=$null
        $env:JUBO_UPDATE_EXPECTED_VERSION='2.0.0'
        $rejected=$false
        try { Apply-Update } catch { $rejected=$_.Exception.Message -match '可用版本已改变' }
        if(!$rejected){throw 'Installer accepted a different release than the one confirmed'}
    } finally {
        $env:JUBO_UPDATE_EXPECTED_VERSION=$expected
        $env:JUBO_UPDATE_OFFLINE_CATALOG=$offline
    }
}
$fixture=Join-Path $Workspace 'fixture'
[IO.Directory]::CreateDirectory("$fixture/assets/updater")|Out-Null
[IO.File]::WriteAllText("$fixture/看直播.exe",'fixture replacement')
[IO.File]::WriteAllText("$fixture/assets/updater/Start-Update.ps1",'# synthetic input')
$rows=@(foreach($f in Get-ChildItem -LiteralPath $fixture -File -Recurse){
    @{path=$f.FullName.Substring($fixture.Length+1).Replace('\','/');size=$f.Length;sha256=(Get-FileHash $f.FullName).Hash}
})
Write-AtomicText "$fixture/manifest.json" (@{releaseVersion='1.0.1';variant='lite';artifacts=$rows}|ConvertTo-Json -Depth 4)
$zip="$Workspace/jubo-live-1.0.1-win-x64-lite.zip"
$stream=[IO.File]::Open($zip,'CreateNew','Write','None')
$archive=[IO.Compression.ZipArchive]::new($stream,[IO.Compression.ZipArchiveMode]::Create)
try{foreach($f in Get-ChildItem -LiteralPath $fixture -File -Recurse){
    $entry=$archive.CreateEntry($f.FullName.Substring($fixture.Length+1).Replace('\','/'))
    $out=$entry.Open();$src=$f.OpenRead();try{$src.CopyTo($out)}finally{$src.Dispose();$out.Dispose()}
}}finally{$archive.Dispose();$stream.Dispose()}
$asset=@{name=[IO.Path]::GetFileName($zip);size=(Get-Item $zip).Length;sha256=(Get-FileHash $zip).Hash}
$second=$asset.Clone();$second.name='jubo-live-1.0.1-win-x64-full.zip'
$record=@{product='cs';version='1.0.1';schema=1;assets=@($asset,$second)}
$bytes=[Text.Encoding]::UTF8.GetBytes(($record|ConvertTo-Json -Compress -Depth 5))
$rsa=[Security.Cryptography.RSACryptoServiceProvider]::new(2048,[Security.Cryptography.CspParameters]::new(24));$rsa.PersistKeyInCsp=$false
function Sign-FixtureCatalog($item){
    $payload=[Text.Encoding]::UTF8.GetBytes(($item|ConvertTo-Json -Compress -Depth 5))
    @{payload=[Convert]::ToBase64String($payload);signature=[Convert]::ToBase64String($rsa.SignData($payload,'SHA256'))}|ConvertTo-Json -Compress
}
try {
    Write-AtomicText "$code/channel-key-cs-v2.xml" $rsa.ToXmlString($false)
    $envelope=@{payload=[Convert]::ToBase64String($bytes);signature=[Convert]::ToBase64String($rsa.SignData($bytes,'SHA256'))}
    $verified=Read-SignedCatalog ($envelope|ConvertTo-Json -Compress)
    if($verified.version -ne '1.0.1' -or (Get-UpdateChannelName) -cne 'channel-v2.json'){throw 'v2 signed fixture'}
    $clock=[DateTimeOffset]::UtcNow
    $unversioned=Sign-FixtureCatalog $record
    $fresh=$record.Clone()
    $fresh.sequence=12
    $fresh.issuedAt=$clock.AddMinutes(-1).ToString('o')
    $fresh.expiresAt=$clock.AddDays(1).ToString('o')
    $fresh.keyId=Get-UpdateKeyId $rsa
    $freshText=Sign-FixtureCatalog $fresh
    $freshRecord=Read-SignedCatalog $freshText
    if(!(Test-CatalogFreshness $freshRecord $clock) -or (Test-CatalogFreshness $freshRecord $clock.AddDays(2))){throw 'signed catalog freshness failed'}
    $cache=Join-Path $Workspace 'catalog-cache'
    $catalogPath=Join-Path $cache (Get-UpdateChannelName)
    & {
        function Receive-PublicFile([uri]$uri,[string]$path,[long]$limit,[int]$seconds,[string]$progressPath){
            $fixtureText=if($uri.Host -eq 'raw.githubusercontent.com'){$unversioned}else{$freshText}
            [IO.File]::WriteAllText($path,$fixtureText)
        }
        [IO.Directory]::CreateDirectory($cache)|Out-Null
        $winner=Get-Catalog
        if($winner.sequence -ne 12 -or [IO.File]::ReadAllText($catalogPath) -cne $freshText){throw 'older first mirror masked newer catalog'}
    }
    $old=Read-SignedCatalog $unversioned
    $kept=Save-VerifiedCatalog $old $unversioned $clock
    if($kept.sequence -ne 12){throw 'older v2 catalog replaced the verified history'}
    $blocked=$false
    try{$null=Save-VerifiedCatalog $old $unversioned $clock -Offline}catch{$blocked=$true}
    if(!$blocked){throw 'offline selection dropped below the verified history'}
    $blocked=$false
    try{$null=Save-VerifiedCatalog $freshRecord $freshText $clock.AddDays(2) -Offline}catch{$blocked=$true}
    if(!$blocked){throw 'expired offline catalog accepted'}
    $conflict=$fresh.Clone()
    $conflict.assets=@($asset.Clone(),$second.Clone())
    $conflict.assets[1].sha256='0'*64
    $conflictText=Sign-FixtureCatalog $conflict
    $blocked=$false
    try{$null=Save-VerifiedCatalog (Read-SignedCatalog $conflictText) $conflictText $clock -Offline}catch{$blocked=$true}
    if(!$blocked){throw 'same sequence conflict in full artifact accepted'}
    $unknownKey=$fresh.Clone()
    $unknownKey.keyId='1'*64
    $blocked=$false
    try{$null=Read-SignedCatalog (Sign-FixtureCatalog $unknownKey)}catch{$blocked=$true}
    if(!$blocked){throw 'mismatching catalog key identifier accepted'}
    Write-Output 'PASS old v2 compatibility, signed freshness, mirror selection, persistent history, and offline catalog checks'
    $oldKey=[Security.Cryptography.RSACryptoServiceProvider]::new(2048,[Security.Cryptography.CspParameters]::new(24));$oldKey.PersistKeyInCsp=$false
    try {
        Write-AtomicText "$code/channel-key.xml" $oldKey.ToXmlString($false)
        $oldEnvelope=@{payload=$envelope.payload;signature=[Convert]::ToBase64String($oldKey.SignData($bytes,'SHA256'))}
        $blocked=$false
        try{$null=Read-SignedCatalog ($oldEnvelope|ConvertTo-Json -Compress)}catch{$blocked=$true}
        if(!$blocked){throw 'the migrated C# updater accepted the legacy signer'}
    } finally {$oldKey.Dispose()}
    $envelope.payload=[Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes('{}'))
    $blocked=$false;try{$null=Read-SignedCatalog ($envelope|ConvertTo-Json -Compress)}catch{$blocked=$true};if(!$blocked){throw 'tampered catalog accepted'}
}finally{$rsa.Dispose()}
$dest=Join-Path $Workspace 'stage'
$null=Expand-VerifiedPackage $zip $dest $asset '1.0.1'
$bad=$asset.Clone();$bad.sha256='0'*64;$blocked=$false
try{$null=Expand-VerifiedPackage $zip ($dest+'-bad') $bad '1.0.1'}catch{$blocked=$true};if(!$blocked){throw 'tampered digest accepted'}
foreach($badPath in '../fixture','/absolute','a:b','foo/../bar','NUL','foo\bar','file.'){
    $blocked=$false;try{$null=Safe-Child $dest $badPath}catch{$blocked=$true};if(!$blocked){throw 'unsafe path accepted'}
}
$installRoot=Join-Path $Workspace 'installed'
Write-AtomicText "$installRoot/看直播.exe" 'old fixture'
Write-AtomicText "$installRoot/data/fixture.txt" 'private fixture'
Write-AtomicText "$installRoot/live-hub.json" '{}'
Install-InPlace $dest
if([IO.File]::ReadAllText("$installRoot/看直播.exe") -ne 'fixture replacement' -or [IO.File]::ReadAllText("$installRoot/data/fixture.txt") -ne 'private fixture' -or [IO.File]::ReadAllText("$installRoot/live-hub.json") -ne '{}'){throw 'replacement or private state incorrect'}
$prior=[IO.File]::ReadAllText("$installRoot/.jubo-updates/previous.txt")
if([IO.File]::ReadAllText("$installRoot/.jubo-updates/$prior/files/看直播.exe") -ne 'old fixture'){throw 'rollback missing'}
Write-Output 'PASS signed catalog, tampering, zip digest, path constraints, in-place update, data preservation and backup'


# Force a mid-transaction failure after changing a different managed file.
Write-AtomicText "$dest/assets/updater/Start-Update.ps1" '# next fixture'
Write-AtomicText "$dest/看直播.exe" 'second fixture'
$lock=[IO.File]::Open("$installRoot/看直播.exe",'Open','Read','Read')
try{
    $failed=$false;try{Install-InPlace $dest}catch{$failed=$true}
    if(!$failed){throw 'locked target unexpectedly updated'}
}finally{$lock.Dispose()}
if([IO.File]::ReadAllText("$installRoot/assets/updater/Start-Update.ps1") -ne '# synthetic input' -or
    [IO.File]::ReadAllText("$installRoot/看直播.exe") -ne 'fixture replacement'){throw 'partial installation not restored'}
# Exercise durable recovery at each logical cut point using only disposable files.
$backupParent=Get-UpdateBackupParent
$managed='assets/updater/Start-Update.ps1'
$oldAsset=Join-Path $installRoot $managed
$exePath=Join-Path $installRoot '看直播.exe'
$replacement=Join-Path $dest '看直播.exe'
$nextAsset=Join-Path $dest $managed
$originalExe=[IO.File]::ReadAllBytes($exePath)
$originalAsset=[IO.File]::ReadAllBytes($oldAsset)
foreach($phase in 'prepared','first-file','all-files','committed'){
    [IO.File]::WriteAllBytes($exePath,$originalExe)
    [IO.File]::WriteAllBytes($oldAsset,$originalAsset)
    $tx=[guid]::NewGuid().ToString('N')
    $txPath=Join-Path $backupParent $tx
    $journal=@(foreach($entry in @(@{rel=$managed;next=$nextAsset},@{rel='看直播.exe';next=$replacement})){
        $target=Join-Path $installRoot $entry.rel
        Replace-FromFile $target (Join-Path (Join-Path $txPath 'files') $entry.rel)
        @{rel=$entry.rel;old=(Get-FileHash -LiteralPath $target).Hash;next=(Get-FileHash -LiteralPath $entry.next).Hash}
    })
    Write-AtomicText (Join-Path $txPath 'plan.json') (ConvertTo-Json -InputObject $journal -Compress)
    Write-AtomicText (Join-Path $backupParent 'pending.txt') $tx
    if($phase -ne 'prepared'){Replace-FromFile $nextAsset $oldAsset}
    if($phase -in 'all-files','committed'){Replace-FromFile $replacement $exePath}
    if($phase -eq 'committed'){Write-AtomicText (Join-Path $txPath 'committed') $tx}
    Complete-UpdateJournal $backupParent $tx
    for($i=0;$i -lt $journal.Count;$i++){
        $entry=$journal[$i]
        $expected=if($phase -eq 'committed'){$entry.next}else{$entry.old}
        if((Get-FileHash -LiteralPath (Join-Path $installRoot $entry.rel)).Hash -ne $expected){throw "Unexpected recovery: $phase"}
    }
    if(Test-Path -LiteralPath (Join-Path $backupParent 'pending.txt')){throw 'Recovery retained a completed transaction'}
    if([IO.File]::ReadAllText("$installRoot/data/fixture.txt") -ne 'private fixture'){throw 'Recovery changed personal data'}
}
if((Get-CSharpUpdateMutex $installRoot 'Gate') -eq (Get-CSharpUpdateMutex ($installRoot+'-other') 'Gate')){throw 'Separate installs share a gate'}
Write-Output 'PASS recovery at four durable transaction boundaries and install-scoped gates'

# Exercise the worker and the actual startup gate together in a disposable host.
$fixtureSource=Join-Path $Workspace 'HealthCandidate.cs'
@'
using System;
using System.IO;
using System.Reflection;
using System.Threading;
[assembly: AssemblyVersion("1.0.2.0")]
internal static partial class LiveHub
{
    static void Main(string[] args)
    {
        if (!AdmitLaunch(args) || args.Length == 0 || args[0] != "healthy") return;
        AcknowledgeUpdateHealth(null);
        string root = AppDomain.CurrentDomain.BaseDirectory;
        for (int i = 0; i < 150 && !File.Exists(Path.Combine(root, "fixture-stop")); i++) Thread.Sleep(100);
    }
}
internal static class Diagnostics
{
    internal static void Report(string message, Exception ex) { Console.Error.WriteLine(message); }
}
'@ | Set-Content -LiteralPath $fixtureSource -Encoding ascii
$csc=Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
$outputExe=Join-Path $dest '看直播.exe'
& $csc /nologo /target:winexe '/r:System.Windows.Forms.dll' '/r:System.Web.Extensions.dll' "/out:$outputExe" $fixtureSource (Join-Path $Source 'src/App/livehub-update-recovery.cs') (Join-Path $Source 'src/App/livehub-brand.cs')
if($LASTEXITCODE -ne 0){throw 'Cannot compile the disposable health fixture'}
function Set-ProgressText([string]$text){Write-Verbose $text}
$previousArgs=$env:JUBO_UPDATE_ARGS
$gate=[Threading.Mutex]::new($false,(Get-CSharpUpdateMutex $installRoot 'Gate'))
$entered=$false
try {
    $entered=$gate.WaitOne(0)
    if(!$entered){throw 'Isolated installer gate was already held'}
    $env:JUBO_UPDATE_ARGS='["exit"]'
    $before=(Get-FileHash -LiteralPath $exePath).Hash
    $failedTransaction=Install-InPlace $dest -DeferConfirmation
    $restart=$true
    $failed=$false
    try{Start-CSharpUpdateCandidate $failedTransaction '1.0.2' ([ref]$restart)}catch{$failed=$true}
    if(!$failed -or !$restart -or (Get-FileHash -LiteralPath $exePath).Hash -ne $before -or
        (Test-Path -LiteralPath (Join-Path $backupParent 'pending.txt'))){throw 'candidate exit did not restore the old program before restarting'}

    $env:JUBO_UPDATE_ARGS='["healthy"]'
    $transaction=Install-InPlace $dest -DeferConfirmation
    if(Test-Path -LiteralPath (Join-Path $transaction.directory 'committed')){throw 'candidate was committed before launch'}
    $restart=$true
    Start-CSharpUpdateCandidate $transaction '1.0.2' ([ref]$restart)
    $reply=[IO.File]::ReadAllLines((Join-Path $transaction.directory 'health.ok'))
    $child=Get-Process -Id ([int]$reply[2]) -ErrorAction SilentlyContinue
    try {
        if($restart -or !$child -or $child.HasExited -or [IO.File]::ReadAllText((Join-Path $backupParent 'previous.txt')) -ne $transaction.id -or
            (Test-Path -LiteralPath (Join-Path $backupParent 'pending.txt'))){throw 'healthy candidate was not committed in place'}
        if([IO.File]::ReadAllText("$installRoot/data/fixture.txt") -ne 'private fixture'){throw 'candidate launch changed fixture user data'}
    }finally {
        [IO.File]::WriteAllText((Join-Path $installRoot 'fixture-stop'),'done')
        if($child){try{if(!$child.WaitForExit(5000)){$child.Kill();$child.WaitForExit()}}finally{$child.Dispose()}}
    }
}finally{
    $env:JUBO_UPDATE_ARGS=$previousArgs
    if($entered){$gate.ReleaseMutex()}
    $gate.Dispose()
}
Write-Output 'PASS startup acknowledgement commits the new version; early exit restores the previous version'

$Product='rust'
$installRoot=Join-Path $Workspace 'artifacts/release-1.0.0';[IO.Directory]::CreateDirectory($installRoot)|Out-Null
$ticket=[guid]::NewGuid().ToString('N');$junction=Join-Path (Split-Path $installRoot -Parent) 'current'
New-Item -Path $junction -ItemType Junction -Target $installRoot|Out-Null
Install-ManagedRust $dest '1.0.1'
if((Get-Item $junction -Force).Target -ne (Join-Path (Split-Path $installRoot -Parent) 'release-1.0.1') -or !(Test-Path $installRoot)){throw 'version switch or rollback lost'}
# Remove only the disposable test junction, never follow its target.
if((Get-Item $junction -Force).LinkType -ne 'Junction'){throw 'unexpected test link'}
[IO.Directory]::Delete($junction,$false)
Write-Output 'PASS in-place failure rollback and Rust version directory switch'
& (Join-Path $PSScriptRoot 'Test-Retention.ps1') -Workspace $Workspace
