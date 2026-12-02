# Launched using the normal application's startup gate after an interrupted update.
$ErrorActionPreference='Stop'
$env:PSModulePath=(Join-Path $PSHOME 'Modules')+';'+$env:PSModulePath
. (Join-Path $PSScriptRoot 'Core.ps1')
. (Join-Path $PSScriptRoot 'Install.ps1')
$Product='cs'
$installRoot=[IO.Path]::GetFullPath($env:JUBO_RECOVER_ROOT).TrimEnd('\')
$exeName=$env:JUBO_RECOVER_EXE
$id=$env:JUBO_RECOVER_ID
$managedRust=$false
$mutex=$null;$held=$false;$recovered=$false;$journal=$null
try {
    if($exeName -notin @('看直播.exe','看直播-mpv.exe') -or $id -cnotmatch '^[a-f0-9]{32}$'){throw '恢复请求无效'}
    $devLayout=$exeName -eq '看直播-mpv.exe' -and ![IO.File]::Exists((Safe-Child $installRoot 'portable.marker'))
    $backupParent=Get-UpdateBackupParent
    $pending=Safe-Child $backupParent 'pending.txt'
    $journal=Safe-Child $backupParent $id
    $engine=Safe-Child $journal 'engine'
    if($PSScriptRoot -ne $engine -and $PSScriptRoot -ne (Safe-Child $installRoot 'assets/updater')){throw '恢复文件位置无效'}
    $owner=Get-Process -Id ([int]$env:JUBO_RECOVER_OWNER) -ErrorAction SilentlyContinue
    if($owner){
        try { $sameProcess=$owner.StartTime.ToUniversalTime().Ticks -eq [long]$env:JUBO_RECOVER_OWNER_START }
        catch {
            if(Get-Process -Id ([int]$env:JUBO_RECOVER_OWNER) -ErrorAction SilentlyContinue){throw}
            $sameProcess=$false
        }
        if($sameProcess -and !$owner.WaitForExit(15000)){throw '等待启动器退出超时'}
    }
    $mutex=[Threading.Mutex]::new($false,(Get-CSharpUpdateMutex $installRoot 'Gate'))
    try{$held=$mutex.WaitOne(15000)}catch [Threading.AbandonedMutexException]{$held=$true}
    if(!$held){throw '另一个更新进程仍在运行'}
    if([IO.File]::Exists($pending) -and [IO.File]::ReadAllText($pending).Trim() -ceq $id){
        Complete-UpdateJournal $backupParent $id
        $recovered=$true
    }
} catch {
    $message=$_.Exception.Message
    if($journal){
        try{Write-AtomicText (Safe-Child $journal 'failure.txt') $message}
        catch [IO.IOException]{Write-Verbose 'Unable to persist recovery error'}
        catch [UnauthorizedAccessException]{Write-Verbose 'No access to the recovery journal'}
    }
    [Console]::Error.WriteLine($message)
    Add-Type -AssemblyName System.Windows.Forms
    [void][Windows.Forms.MessageBox]::Show(('无法恢复未完成的更新。请保留程序目录和回退副本。' + [Environment]::NewLine + $message),'看直播')
    exit 1
} finally {
    if($mutex){if($held){$mutex.ReleaseMutex()};$mutex.Dispose()}
}
if($recovered){Restart-Owner}
