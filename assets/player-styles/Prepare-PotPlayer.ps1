param([Parameter(Mandatory)][string]$Player, [switch]$CacheOnly,
    [string]$CacheRoot = (Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'JuboLive/player-styles'))
$ErrorActionPreference = 'Stop'
$env:PSModulePath = (Join-Path $PSHOME 'Modules') + ';' + $env:PSModulePath
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)

try {
    $playerFile = Get-Item -LiteralPath $Player
    if ($playerFile.Name -ine 'PotPlayerMini64.exe' -and $playerFile.Name -ine 'PotPlayer64.exe') {
        throw '定制外观需要 64 位 PotPlayer。'
    }
    $installed = $playerFile.Directory.FullName
    $source = Join-Path $PSScriptRoot 'fluent-glass'
    $defaultSkin = Get-Item -LiteralPath (Join-Path $installed 'Skins/Default.dsf')
    $mini = Get-Item -LiteralPath (Join-Path $installed 'PotPlayerMini64.exe')
    $libraries = @(Get-ChildItem -LiteralPath $installed -File -Filter '*.dll' | Sort-Object Name)
    $files = @($mini, $defaultSkin) + $libraries
    $manifest = Join-Path $PSScriptRoot 'fluent-glass.sha256'
    $recipeHash = (Get-FileHash -LiteralPath $manifest).Hash
    $keyParts = @($installed, $recipeHash) + @($files | ForEach-Object {
        $_.Name + ':' + $_.Length + ':' + $_.LastWriteTimeUtc.Ticks
    })
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $key = [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes(($keyParts -join '|')))).Replace('-','') }
    finally { $sha.Dispose() }

    $cache = [IO.Path]::GetFullPath($CacheRoot)
    $runtime = Join-Path $cache $key
    $exe = Join-Path $runtime 'PotPlayerMini64.exe'
    $requiredFiles = @('PotPlayerMini64.exe','PotPlayer64.dll','Skins/FluentGlass.dsf','PotPlayerMini64.ini')
    $missing = @($requiredFiles | Where-Object { ![IO.File]::Exists((Join-Path $runtime $_)) })
    if ($missing.Count -eq 0) {
        [Console]::Write($exe)
        exit 0
    }
    if ($CacheOnly) { exit 3 }
    [IO.Directory]::CreateDirectory($cache) | Out-Null
    $mutex = [Threading.Mutex]::new($false, "Local\JuboLive-FluentGlass-$key")
    $held = $false
    try {
        try { $held = $mutex.WaitOne([TimeSpan]::FromMinutes(10)) }
        catch [Threading.AbandonedMutexException] { $held = $true }
        if (-not $held) { throw '另一场皮肤准备尚未完成，请稍后重试。' }
        $missing = @($requiredFiles | Where-Object { ![IO.File]::Exists((Join-Path $runtime $_)) })
        if ($missing.Count -ne 0) {
            if ([IO.Directory]::Exists($runtime)) { throw '外观缓存不完整，原播放器仍可使用。' }
            $stage = Join-Path $cache ([Guid]::NewGuid().ToString('N'))
            [IO.Directory]::CreateDirectory($stage) | Out-Null
            try {
                foreach ($record in Get-Content -LiteralPath $manifest -Encoding UTF8) {
                    $digest, $name = $record -split '  ', 2
                    if ($digest -notmatch '^[0-9a-f]{64}$' -or $name -notmatch '^[A-Za-z0-9_./-]+$' -or $name.Contains('..') -or $name.StartsWith('/')) { throw '皮肤资源清单无效。' }
                    $file = Join-Path $source $name
                    if ((Get-FileHash -LiteralPath $file).Hash -ne $digest) { throw '皮肤资源校验失败，请重新解压软件。' }
                }
                $built = Join-Path $stage 'player'
                $skins = Join-Path $built 'Skins'
                [IO.Directory]::CreateDirectory($skins) | Out-Null
                . (Join-Path $source 'tools/Merge-PotPlayerSkin.ps1')
                Merge-PotPlayerSkin $defaultSkin.FullName $source (Join-Path $skins 'FluentGlass.dsf')
                foreach ($file in @($mini) + $libraries) {
                    [IO.File]::Copy($file.FullName, (Join-Path $built $file.Name))
                }
                $language = Join-Path $installed 'Language/Chinese(Simplified).ini'
                if ([IO.File]::Exists($language)) {
                    $languageFolder = [IO.Directory]::CreateDirectory((Join-Path $built 'Language'))
                    [IO.File]::Copy($language, (Join-Path $languageFolder.FullName 'Chinese(Simplified).ini'))
                }
                @'
[Settings]
LastSkinName=FluentGlass.dsf
LastSkinXmlName=VideoSkin.xml
LastSkinXmlNameVideo=VideoSkin.xml
LastSkinXmlNameAudio=AudioSkin.xml
LanguageIni=Chinese(Simplified).ini
CheckAutoUpdate=0
AutoUpdateStart=0
AutoHideSkin=0
SkinUseOsc=0
RememberPosition=1
StartCenterPos=1
MultipleInstance=1
PlayListWindowVisible=0
[Positions]
MainWidth2=1120
MainHeight2=725
'@ | Set-Content -LiteralPath (Join-Path $built 'PotPlayerMini64.ini') -Encoding Unicode
                foreach ($required in $requiredFiles) {
                    if (-not [IO.File]::Exists((Join-Path $built $required))) { throw '定制播放器生成不完整。' }
                }
                [IO.Directory]::Move($built,$runtime)
            } finally {
                $resolved = [IO.Path]::GetFullPath($stage)
                if ([IO.Path]::GetDirectoryName($resolved) -eq [IO.Path]::GetFullPath($cache) -and [IO.Path]::GetFileName($resolved) -match '^[0-9a-f]{32}$') {
                    Remove-Item -LiteralPath $resolved -Recurse -Force
                }
            }
        }
        [Console]::Write($exe)
    } finally {
        if ($held) { $mutex.ReleaseMutex() }
        $mutex.Dispose()
    }
} catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 1
}
