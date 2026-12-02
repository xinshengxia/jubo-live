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
