param([Parameter(Mandatory)][string]$Workspace, [string]$StyleDirectory)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
if (!$StyleDirectory) { $StyleDirectory = Join-Path (Split-Path -Parent $PSScriptRoot) 'assets/player-styles' }
$script = Join-Path $StyleDirectory 'Prepare-PotPlayer.ps1'
$fixture = Join-Path ([IO.Path]::GetFullPath($Workspace)) ('pot-style-' + [Guid]::NewGuid().ToString('N'))
$install = Join-Path $fixture 'player'
$skins = Join-Path $install 'Skins'
$cache = Join-Path $fixture 'cache'
[IO.Directory]::CreateDirectory($skins) | Out-Null
$player = Join-Path $install 'PotPlayerMini64.exe'
$settings = Join-Path $install 'Skins/Default.dsf'
$dll = Join-Path $install 'PotPlayer64.dll'
foreach ($part in @($player, $dll)) { [IO.File]::WriteAllText($part, 'synthetic player contents') }
$archive = [IO.Compression.ZipFile]::Open($settings, [IO.Compression.ZipArchiveMode]::Create)
try {
    $structure = @'
#include<Common.txt>
#if<SkinType==Touch>
<MainSkinAreaOscInside></MainSkinAreaOscInside>
#if<SkinType==Touch>
<MainSkinArea></MainSkinArea>
'@
    foreach ($name in 'VideoSkin.xml','AudioSkin.xml','SubCommon.txt','Common.txt','Logo.txt') {
        $writer = [IO.StreamWriter]::new($archive.CreateEntry($name).Open())
        try { $writer.Write($structure) } finally { $writer.Dispose() }
    }
    $bitmap = [Drawing.Bitmap]::new(4,4)
    $pixels = [IO.MemoryStream]::new()
    try {
        $bitmap.Save($pixels,[Drawing.Imaging.ImageFormat]::Png)
        $pixels.Position = 0
        $entry = $archive.CreateEntry('Main.png').Open()
        try { $pixels.CopyTo($entry) } finally { $entry.Dispose() }
    } finally { $bitmap.Dispose(); $pixels.Dispose() }
} finally { $archive.Dispose() }
$original = Get-FileHash -LiteralPath $player,$settings,$dll

$shell = Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell/v1.0/powershell.exe'
function Start-StylePreparation([switch]$CacheOnly) {
    $start = [Diagnostics.ProcessStartInfo]::new($shell)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.StandardOutputEncoding = [Text.Encoding]::UTF8
    $start.StandardErrorEncoding = [Text.Encoding]::UTF8
    $start.Environment['PATH'] = (Join-Path $env:SystemRoot 'System32')+';'+$env:SystemRoot
    foreach ($argument in @('-NoProfile','-NonInteractive','-ExecutionPolicy','Bypass','-File',$script,
        '-Player',$player,'-CacheRoot',$cache)) {
        $start.ArgumentList.Add($argument)
    }
    if ($CacheOnly) { $start.ArgumentList.Add('-CacheOnly') }
    [Diagnostics.Process]::Start($start)
}

function Read-PreparationResult([Diagnostics.Process]$Process) {
    try {
        $stdout = $Process.StandardOutput.ReadToEndAsync()
        $stderr = $Process.StandardError.ReadToEndAsync()
        if (!$Process.WaitForExit(20000)) {
            $Process.Kill($true)
            $Process.WaitForExit()
            throw '外观缓存检查超时。'
        }
        [pscustomobject]@{ Code = $Process.ExitCode; Path = $stdout.GetAwaiter().GetResult().Trim();
            ErrorText = $stderr.GetAwaiter().GetResult().Trim() }
    } finally { $Process.Dispose() }
}

$result = Read-PreparationResult (Start-StylePreparation -CacheOnly)
if ($result.Code -ne 3 -or $result.Path -or (Test-Path -LiteralPath $cache)) { throw '冷缓存不得创建目录或调用生成器。' }

$cold = Read-PreparationResult (Start-StylePreparation)
if ($cold.Code -ne 0 -or ![IO.File]::Exists($cold.Path)) { throw "冷缓存准备失败：$($cold.ErrorText)" }
$runtime = Split-Path -Parent $cold.Path
$defaults = [IO.File]::ReadAllText((Join-Path $runtime 'PotPlayerMini64.ini'))
if ($defaults -notmatch '(?m)^\[Positions\]\r?\nPlayListWindowVisible=0\r?$') {
    throw '首次启动的播放列表应在窗口位置设置中隐藏。'
}
$expectedSettings = "[Settings]`r`nCustomFixtureValue=1`r`n"
[IO.File]::WriteAllText((Join-Path $runtime 'PotPlayerMini64.ini'),$expectedSettings)
$warm = Read-PreparationResult (Start-StylePreparation -CacheOnly)
if ($warm.Code -ne 0 -or $warm.Path -cne $cold.Path) { throw '完整缓存或已改设置未复用。' }

function Test-RepairedCache([string]$Old, $Repair) {
    if ($Repair.Code -ne 0 -or ![IO.File]::Exists($Repair.Path)) { throw "缓存重建失败：$($Repair.ErrorText)" }
    $ready = Split-Path -Parent $Repair.Path
    if ($ready -eq $Old -or ![IO.Directory]::Exists($Old)) { throw '重建必须保留上一个播放器目录。' }
    if ([IO.File]::ReadAllText((Join-Path $ready 'PotPlayerMini64.ini')) -cne $expectedSettings -or
        (Get-FileHash -LiteralPath (Join-Path $ready 'PotPlayer64.dll')).Hash -ne (Get-FileHash -LiteralPath $dll).Hash) {
        throw '设置或播放器 DLL 回读不符。'
    }
    return $ready
}

# Missing receipt exercises migration of the older layout, preserving the INI.
[IO.File]::Delete((Join-Path $runtime 'runtime-integrity.json'))
$runtime = Test-RepairedCache $runtime (Read-PreparationResult (Start-StylePreparation))

$lost = Join-Path $runtime 'PotPlayer64.dll'
[IO.File]::Delete($lost)
$probe = Read-PreparationResult (Start-StylePreparation -CacheOnly)
if ($probe.Code -ne 3 -or [IO.File]::Exists($lost)) { throw 'CacheOnly 不得使用或重建部分缓存。' }
$first = Start-StylePreparation
$second = Start-StylePreparation
$repair = Read-PreparationResult $first
$other = Read-PreparationResult $second
if ($repair.Code -ne 0 -or $other.Code -ne 0 -or $repair.Path -cne $other.Path) { throw '并行准备必须共用同一个已修复缓存。' }
$runtime = Test-RepairedCache $runtime $repair

foreach ($fault in @('', 'short', 'SYNTHETIC PLAYER CONTENTS')) {
    [IO.File]::WriteAllText((Join-Path $runtime 'PotPlayer64.dll'),$fault)
    $runtime = Test-RepairedCache $runtime (Read-PreparationResult (Start-StylePreparation))
}
$warm = Read-PreparationResult (Start-StylePreparation -CacheOnly)
if ($warm.Code -ne 0 -or (Split-Path -Parent $warm.Path) -ne $runtime) { throw '没有复用最后提交的健康缓存。' }
$pointer = Get-ChildItem -LiteralPath $cache -Filter '*.current' -File | Select-Object -First 1
[IO.File]::WriteAllText($pointer.FullName,'')
$recovered = Read-PreparationResult (Start-StylePreparation -CacheOnly)
if ($recovered.Code -ne 0 -or $recovered.Path -cne $warm.Path) { throw '索引损坏时未找到最近的完整播放器副本。' }
if (Compare-Object $original (Get-FileHash -LiteralPath $player,$settings,$dll) -Property Path,Hash) { throw '原播放器安装发生变化。' }
Write-Output 'PASS: Fluent Glass 无 Python、缓存迁移、并行重建、缺失/空/截断/同长度损坏、索引恢复和设置保留。'
