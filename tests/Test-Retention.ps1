param([Parameter(Mandatory)][string]$Workspace)
$ErrorActionPreference='Stop'
$Source=Split-Path $PSScriptRoot -Parent
$exe='看直播.exe'
$rust=$exe -eq 'live-hub-rust.exe'
$root=Join-Path $Workspace ('retention-'+[guid]::NewGuid().ToString('N'))
. (Join-Path $Source 'tools/StableSdk.ps1')
$worker=Join-Path $env:SystemRoot 'System32/WindowsPowerShell/v1.0/powershell.exe'
function New-ExampleRelease([string]$path,[string]$number,[string]$originalName=$exe) {
    [IO.Directory]::CreateDirectory((Join-Path $path 'assets'))|Out-Null
    Copy-Item -LiteralPath "$Source/assets/updater" -Destination "$path/assets" -Recurse
    $code=Join-Path $root 'Example.cs'
    [IO.File]::WriteAllText($code,('[assembly:System.Reflection.AssemblyProduct("聚播（Jubo Live）")][assembly:System.Reflection.AssemblyFileVersion("'+$number+'.0")] class Example { static void Main(){} }'))
    New-JuboFixture -Output "$path/$originalName" -Program $code
    if($LASTEXITCODE){throw 'Fixture build failed'}
    if($originalName -ne $exe){[IO.File]::Move("$path/$originalName","$path/$exe")}
    [IO.File]::WriteAllText("$path/portable.marker",'synthetic')
    $rows=@(foreach($file in Get-ChildItem -LiteralPath $path -File -Recurse){
        @{path=$file.FullName.Substring($path.Length+1).Replace('\','/');sha256=(Get-FileHash $file.FullName).Hash;size=$file.Length}
    })
    $manifest=if($rust){@{schema='livehub-rust-release/1';stage='release';target='windows-x64';version=$number;files=$rows}}
              else{@{releaseVersion=$number;artifacts=$rows}}
    [IO.File]::WriteAllText("$path/manifest.json",($manifest|ConvertTo-Json -Depth 5))
    if($rust){[IO.File]::WriteAllText("$path/manifest.json.sha256",(Get-FileHash "$path/manifest.json").Hash+'  manifest.json')}
}
function Invoke-Retention([string]$path,[string]$expectedError='',[string]$transaction=$keep) {
    $arguments=@('-NoProfile','-NonInteractive','-ExecutionPolicy','Bypass','-File',"$path/assets/updater/Retain-Versions.ps1",'-Version','1.0.3')
    if(!$rust){$arguments+=@('-Transaction',$transaction)}
    if($expectedError){
        $ErrorActionPreference='Continue'
        $PSNativeCommandUseErrorActionPreference=$false
        $log=(& $worker @arguments 2>&1) -join [Environment]::NewLine
        if($LASTEXITCODE -ne 1 -or !$log.Contains($expectedError)){throw "Expected rejection $expectedError, got $log"}
        return
    }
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

    # A local csc build and a renamed release can alternate at the same development entry.
    $devExe='看直播-mpv.exe'
    New-ExampleRelease "$root/local-second" '1.0.2' $devExe
    New-ExampleRelease "$root/local-third" '1.0.3' $devExe
    New-ExampleRelease "$root/other" '1.0.3' 'other.exe'
    Invoke-Retention "$root/local-third" 'Unknown program'
    [IO.File]::Delete("$root/local-third/portable.marker")
    Invoke-Retention "$root/local-third" 'Unknown program'
    $exeName=$devExe
    $env:JUBO_UPDATE_EXE=$devExe
    Copy-Item -LiteralPath "$root/local-third/$exe" -Destination "$installRoot/$devExe"
    Invoke-Retention $installRoot 'Unknown program'
    Write-Output 'PASS standard launcher and portable marker reject the development PE name'

    $devLayout=$true
    foreach($current in 'release','local'){
        $installRoot=Join-Path $root "development-$current"
        New-ExampleRelease $installRoot '1.0.1' $devExe
        [IO.File]::Move("$installRoot/$exe","$installRoot/$devExe")
        [IO.File]::Delete("$installRoot/portable.marker")
        $parent=Get-UpdateBackupParent
        $second=if($current -eq 'release'){"$root/local-second"}else{"$root/second"}
        $third=if($current -eq 'release'){"$root/third"}else{"$root/local-third"}
        Install-InPlace $second
        $first=[IO.File]::ReadAllText("$parent/previous.txt").Trim()
        Install-InPlace $third
        $keep=[IO.File]::ReadAllText("$parent/previous.txt").Trim()
        $previousFile="$parent/$keep/files/$devExe"
        $expiredFile="$parent/$first/files/$devExe"
        $extra="$parent/$first/favorites.json"
        [IO.File]::WriteAllText($extra,'synthetic')
        if($current -eq 'release'){
            Invoke-Retention $installRoot -transaction $first
            $env:JUBO_UPDATE_VERSION='1.0.1'
            Invoke-Retention $installRoot 'Previous version not confirmed'
            $env:JUBO_UPDATE_VERSION='1.0.2'
            if(!(Test-Path -LiteralPath $expiredFile)){throw 'Pruned despite wrong transaction or previous version'}
            Write-Output 'PASS mismatched transaction and previous version leave the old backup intact'
        }
        Copy-Item -LiteralPath "$root/other/$exe" -Destination "$installRoot/$devExe" -Force
        Invoke-Retention $installRoot 'Unknown program'
        Copy-Item -LiteralPath "$third/$exe" -Destination "$installRoot/$devExe" -Force
        [IO.File]::AppendAllText($previousFile,'tampered')
        Invoke-Retention $installRoot 'Modified or incomplete program file'
        if(!(Test-Path -LiteralPath $expiredFile)){throw 'Pruned despite rejected identity or hash'}
        Copy-Item -LiteralPath "$second/$exe" -Destination $previousFile -Force
        Invoke-Retention $installRoot
        if((Test-Path -LiteralPath $expiredFile) -or (Get-FileHash $previousFile).Hash -ne (Get-FileHash "$second/$exe").Hash -or
           [IO.File]::ReadAllText($extra) -ne 'synthetic'){throw 'Unexpected development retention'}
        Write-Output "PASS development $current entry, mixed PE names, rejected identity/hash and preserved extra data"
    }

}finally{
    $env:JUBO_UPDATE_VERSION=$oldVersion
    $env:JUBO_UPDATE_EXE=$oldExe
}
