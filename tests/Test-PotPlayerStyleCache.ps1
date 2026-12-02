param([Parameter(Mandatory)][string]$Workspace)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$script = Join-Path $root 'assets/player-styles/Prepare-PotPlayer.ps1'
$fixture = Join-Path ([IO.Path]::GetFullPath($Workspace)) ('pot-style-' + [Guid]::NewGuid().ToString('N'))
$install = Join-Path $fixture 'player'
$skins = Join-Path $install 'Skins'
$cache = Join-Path $fixture 'cache'
[IO.Directory]::CreateDirectory($skins) | Out-Null
$player = Join-Path $install 'PotPlayerMini64.exe'
$settings = Join-Path $install 'Skins/Default.dsf'
$dll = Join-Path $install 'PotPlayer64.dll'
foreach ($part in @($player, $settings, $dll)) { [IO.File]::WriteAllText($part, 'synthetic') }
[object[]]$files = @((Get-Item -LiteralPath $player), (Get-Item -LiteralPath $settings), (Get-Item -LiteralPath $dll))
$recipe = (Get-FileHash -LiteralPath (Join-Path (Split-Path -Parent $script) 'fluent-glass.sha256')).Hash
$parts = @($install, $recipe) + @($files | ForEach-Object { $_.Name + ':' + $_.Length + ':' + $_.LastWriteTimeUtc.Ticks })
$sha = [Security.Cryptography.SHA256]::Create()
try { $key = [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes(($parts -join '|')))).Replace('-','') }
finally { $sha.Dispose() }

$shell = Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell/v1.0/powershell.exe'
function Read-StyleCache {
    $start = [Diagnostics.ProcessStartInfo]::new($shell)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.StandardOutputEncoding = [Text.Encoding]::UTF8
    $start.StandardErrorEncoding = [Text.Encoding]::UTF8
    foreach ($argument in @('-NoProfile','-NonInteractive','-ExecutionPolicy','Bypass','-File',$script,
        '-Player',$player,'-CacheRoot',$cache,'-CacheOnly')) {
        $start.ArgumentList.Add($argument)
    }
    $process = [Diagnostics.Process]::Start($start)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(15000)) {
            $process.Kill($true)
            $process.WaitForExit()
            throw '外观缓存检查超时。'
        }
        $null = $stderr.GetAwaiter().GetResult()
        [pscustomobject]@{ Code = $process.ExitCode; Path = $stdout.GetAwaiter().GetResult().Trim() }
    } finally { $process.Dispose() }
}
$result = Read-StyleCache
if ($result.Code -ne 3 -or $result.Path -or (Test-Path -LiteralPath $cache)) { throw '冷缓存不得创建目录或调用生成器。' }

$ready = Join-Path $cache $key
[IO.Directory]::CreateDirectory((Join-Path $ready 'Skins')) | Out-Null
foreach ($part in @('PotPlayerMini64.exe', 'PotPlayer64.dll', 'PotPlayerMini64.ini', 'Skins/FluentGlass.dsf')) {
    [IO.File]::WriteAllText((Join-Path $ready $part), 'cached fixture')
}
$result = Read-StyleCache
if ($result.Code -ne 0 -or $result.Path -cne (Join-Path $ready 'PotPlayerMini64.exe')) { throw '完整缓存应立即解析到已准备播放器。' }

[IO.File]::Delete((Join-Path $ready 'Skins/FluentGlass.dsf'))
$result = Read-StyleCache
if ($result.Code -ne 3 -or $result.Path) { throw '部分缓存不得用于起播。' }
Write-Output 'PASS: Fluent Glass CacheOnly 冷缓存、完整缓存、部分缓存。'
