param([Parameter(Mandatory)][string]$Source,[Parameter(Mandatory)][string]$Launcher,[Parameter(Mandatory)][string]$Workspace)
$ErrorActionPreference='Stop'
if(Test-Path -LiteralPath $Workspace){throw 'Fresh fixture directory required'}
[IO.Directory]::CreateDirectory($Workspace)|Out-Null
$root=Join-Path $Workspace 'portable'
$update=Join-Path $root '.jubo-updates'
$id=[guid]::NewGuid().ToString('N')
$journal=Join-Path $update $id
$engine=Join-Path $journal 'engine'
$backup=Join-Path $journal 'files'
[IO.Directory]::CreateDirectory($engine)|Out-Null
[IO.Directory]::CreateDirectory($backup)|Out-Null
foreach($name in 'Core.ps1','Install.ps1','Recover-Update.ps1'){
    Copy-Item -LiteralPath (Join-Path $Source "assets/updater/$name") -Destination $engine
}
$exe='看直播.exe'
$current=Join-Path $root $exe
$prior=Join-Path $backup $exe
$marker=Join-Path $root 'recovered.txt'
$testProgram=Join-Path $Workspace 'fixtures.cs'
@"
static class Fixture {
    static void Main() { System.IO.File.WriteAllText("recovered.txt", "prior build started"); }
}
"@ | Set-Content -Encoding ascii -LiteralPath $testProgram
$csc=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
& $csc /nologo /target:winexe "/out:$prior" $testProgram
if($LASTEXITCODE){throw 'Failed to compile synthetic rollback launcher'}
Copy-Item -LiteralPath $Launcher -Destination $current
$expected=(Get-FileHash -LiteralPath $prior).Hash
@(@{rel=$exe;old=$expected;next=(Get-FileHash -LiteralPath $current).Hash}) |
    ConvertTo-Json -AsArray | Set-Content -LiteralPath (Join-Path $journal 'plan.json') -Encoding utf8
Set-Content -LiteralPath (Join-Path $update 'pending.txt') -Value $id -Encoding ascii
$process=Start-Process -FilePath $current -WorkingDirectory $root -WindowStyle Hidden -PassThru
try {
    if(!$process.WaitForExit(15000)){throw 'Startup failed to pass control to the recovery worker'}
    $watch=[Diagnostics.Stopwatch]::StartNew()
    while(!(Test-Path -LiteralPath $marker) -and $watch.Elapsed.TotalSeconds -lt 15){Start-Sleep -Milliseconds 100}
    if(!(Test-Path -LiteralPath $marker) -or (Get-FileHash -LiteralPath $current).Hash -ne $expected -or
        (Test-Path -LiteralPath (Join-Path $update 'pending.txt'))){throw 'Normal startup did not restore and start the prior build'}
    'PASS normal executable entry restored a pending transaction, replaced the binary and launched the previous fixture'
}finally{
    if(!$process.HasExited){Stop-Process -Id $process.Id}
    $process.Dispose()
}

# Compile the production startup gate into a minimal offline host. The test
# calls the same acknowledgement as the GUI after its synthetic startup.
$healthRoot=Join-Path $Workspace 'health-fixture'
$healthBackup=Join-Path $healthRoot '.jubo-updates'
$healthId=[guid]::NewGuid().ToString('N')
$healthNonce=[guid]::NewGuid().ToString('N')
$healthJournal=Join-Path $healthBackup $healthId
[IO.Directory]::CreateDirectory($healthJournal)|Out-Null
$healthSource=Join-Path $Workspace 'health-startup.cs'
@'
using System;
using System.Reflection;
[assembly: AssemblyVersion("1.0.2.0")]
internal static partial class LiveHub
{
    static void Main(string[] args)
    {
        if (AdmitLaunch(args)) AcknowledgeUpdateHealth(null);
    }
}
internal static class Diagnostics
{
    internal static void Report(string message, Exception ex) { Console.Error.WriteLine(message); }
}
'@ | Set-Content -LiteralPath $healthSource -Encoding ascii
$healthExe=Join-Path $healthRoot $exe
& $csc /nologo /target:winexe '/r:System.Windows.Forms.dll' '/r:System.Web.Extensions.dll' "/out:$healthExe" $healthSource (Join-Path $Source 'src/App/livehub-update-recovery.cs') (Join-Path $Source 'src/App/livehub-brand.cs')
if($LASTEXITCODE){throw 'Failed to compile startup health fixture'}
Set-Content -LiteralPath (Join-Path $healthBackup 'pending.txt') -Value $healthId -Encoding ascii -NoNewline
$worker=Get-Process -Id $PID
try {
    $lease=$healthNonce+[char]10+'1.0.2'+[char]10+$worker.Id+[char]10+$worker.StartTime.ToUniversalTime().Ticks
} finally {$worker.Dispose()}
[IO.File]::WriteAllText((Join-Path $healthJournal 'health.request'),$lease)
. (Join-Path $Source 'assets/updater/Install.ps1')
$gate=[Threading.Mutex]::new($false,(Get-CSharpUpdateMutex $healthRoot 'Gate'))
$held=$false
$oldId=$env:JUBO_UPDATE_HEALTH_ID
$oldNonce=$env:JUBO_UPDATE_HEALTH_NONCE
$reply=Join-Path $healthJournal 'health.ok'
try {
    $held=$gate.WaitOne(0)
    if(!$held){throw 'Isolated health fixture gate was already held'}
    $env:JUBO_UPDATE_HEALTH_ID=$healthId
    $env:JUBO_UPDATE_HEALTH_NONCE=[guid]::NewGuid().ToString('N')
    $invalid=Start-Process -FilePath $healthExe -WindowStyle Hidden -PassThru
    try {
        if(!$invalid.WaitForExit(5000) -or $invalid.ExitCode -ne 2 -or (Test-Path -LiteralPath $reply)){
            throw 'A launch without the pending request nonce reached the acknowledgement'
        }
    }finally{if(!$invalid.HasExited){$invalid.Kill();$invalid.WaitForExit()};$invalid.Dispose()}

    $env:JUBO_UPDATE_HEALTH_NONCE=$healthNonce
    $valid=Start-Process -FilePath $healthExe -WindowStyle Hidden -PassThru
    try {
        if(!$valid.WaitForExit(5000) -or $valid.ExitCode -ne 0 -or !(Test-Path -LiteralPath $reply)){
            throw 'An admitted update child did not acknowledge startup'
        }
        $expectedReply=$healthNonce+[char]10+'1.0.2'+[char]10+$valid.Id
        if([IO.File]::ReadAllText($reply) -cne $expectedReply -or !(Test-Path -LiteralPath (Join-Path $healthBackup 'pending.txt'))){
            throw 'Acknowledgement was not bound to the candidate or committed the pending journal early'
        }
    }finally{if(!$valid.HasExited){$valid.Kill();$valid.WaitForExit()};$valid.Dispose()}
}finally{
    $env:JUBO_UPDATE_HEALTH_ID=$oldId
    $env:JUBO_UPDATE_HEALTH_NONCE=$oldNonce
    if($held){$gate.ReleaseMutex()}
    $gate.Dispose()
}
'PASS startup gate admits only the matching health candidate while the installer holds the gate'
