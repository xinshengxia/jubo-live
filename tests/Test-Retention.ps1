param([Parameter(Mandatory)][string]$Workspace)
$ErrorActionPreference='Stop'
$Source=Split-Path $PSScriptRoot -Parent
$exe='看直播.exe'
$rust=$exe -eq 'live-hub-rust.exe'
$root=Join-Path $Workspace ('retention-'+[guid]::NewGuid().ToString('N'))
$bin=Join-Path $env:SystemRoot 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
$worker=Join-Path $env:SystemRoot 'System32/WindowsPowerShell/v1.0/powershell.exe'
function New-ExampleRelease([string]$path,[string]$number) {
    [IO.Directory]::CreateDirectory((Join-Path $path 'assets'))|Out-Null
    Copy-Item -LiteralPath "$Source/assets/updater" -Destination "$path/assets" -Recurse
    $code=Join-Path $root 'Example.cs'
    [IO.File]::WriteAllText($code,('[assembly:System.Reflection.AssemblyFileVersion("'+$number+'.0")] class Example { static void Main(){} }'))
    & $bin /nologo /target:winexe "/out:$path/$exe" $code
    if($LASTEXITCODE){throw 'Fixture build failed'}
    [IO.File]::WriteAllText("$path/portable.marker",'synthetic')
    $rows=@(foreach($file in Get-ChildItem -LiteralPath $path -File -Recurse){
        @{path=$file.FullName.Substring($path.Length+1).Replace('\','/');sha256=(Get-FileHash $file.FullName).Hash;size=$file.Length}
    })
    $manifest=if($rust){@{schema='livehub-rust-release/1';stage='release';target='windows-x64';version=$number;files=$rows}}
              else{@{releaseVersion=$number;artifacts=$rows}}
    [IO.File]::WriteAllText("$path/manifest.json",($manifest|ConvertTo-Json -Depth 5))
    if($rust){[IO.File]::WriteAllText("$path/manifest.json.sha256",(Get-FileHash "$path/manifest.json").Hash+'  manifest.json')}
}
function Invoke-Retention([string]$path) {
    $arguments=@('-NoProfile','-NonInteractive','-ExecutionPolicy','Bypass','-File',"$path/assets/updater/Retain-Versions.ps1",'-Version','1.0.3')
    if(!$rust){$arguments+=@('-Transaction',$keep)}
    & $worker @arguments
    if($LASTEXITCODE){throw 'Retention worker failed'}
}
$oldVersion=$env:JUBO_UPDATE_VERSION
$oldExe=$env:JUBO_UPDATE_EXE
try {
    $env:JUBO_UPDATE_VERSION='1.0.2'
    $env:JUBO_UPDATE_EXE=$exe
    $installRoot=Join-Path $root 'portable'
    New-ExampleRelease $installRoot '1.0.1'
    New-ExampleRelease "$root/second" '1.0.2'
    New-ExampleRelease "$root/third" '1.0.3'
    $Product=if($rust){'rust'}else{'cs'}
    $devLayout=$false
    $exeName=$exe
    . "$Source/assets/updater/Core.ps1"
    . "$Source/assets/updater/Install.ps1"
    $parent=Join-Path $installRoot '.jubo-updates'
    Install-InPlace "$root/second"
    $first=[IO.File]::ReadAllText("$parent/previous.txt").Trim()
    [IO.File]::WriteAllText("$parent/$first/favorites.json",'synthetic')
    Install-InPlace "$root/third"
    $keep=[IO.File]::ReadAllText("$parent/previous.txt").Trim()
    [IO.File]::WriteAllText("$parent/pending.txt",$keep)
    Invoke-Retention $installRoot
    if(!(Test-Path "$parent/$first/files/$exe")){throw 'Pruned while pending'}
    [IO.File]::Delete("$parent/pending.txt")
    Invoke-Retention $installRoot
    Invoke-Retention $installRoot
    if((Test-Path "$parent/$first/files/$exe") -or !(Test-Path "$parent/$keep/files/$exe") -or
       [IO.File]::ReadAllText("$parent/$first/favorites.json") -ne 'synthetic'){throw 'Unexpected portable retention'}
    Write-Output 'PASS pending guard, previous rollback, stale files, extra data and idempotence'

}finally{
    $env:JUBO_UPDATE_VERSION=$oldVersion
    $env:JUBO_UPDATE_EXE=$oldExe
}
