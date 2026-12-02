param([Parameter(Mandatory)][string]$Player, [switch]$CacheOnly,
    [string]$CacheRoot = (Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'JuboLive/player-styles'))
$ErrorActionPreference = 'Stop'
$env:PSModulePath = (Join-Path $PSHOME 'Modules') + ';' + $env:PSModulePath
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)

function Test-CacheDirectory([string]$Directory) {
    $item = Get-Item -LiteralPath $Directory -Force -ErrorAction SilentlyContinue
    return $item -and $item.PSIsContainer -and !($item.Attributes -band [IO.FileAttributes]::ReparsePoint)
}

function Get-CacheRuntime([string]$Cache, [string]$Key, [string]$Pointer) {
    $pattern = '^' + $Key + '-[0-9a-f]{32}$'
    $pointerFile = Get-Item -LiteralPath $Pointer -Force -ErrorAction SilentlyContinue
    if ($pointerFile -and !$pointerFile.PSIsContainer -and $pointerFile.Length -le 128 -and
        !($pointerFile.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        $stream = [IO.File]::Open($Pointer, 'Open', 'Read', ([IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete))
        try {
            $reader = [IO.StreamReader]::new($stream)
            try { $name = $reader.ReadToEnd() } finally { $reader.Dispose() }
        } finally { $stream.Dispose() }
        if ($name -cmatch $pattern) {
            $active = Join-Path $Cache $name
            if (Test-CacheDirectory $active) { return $active }
        }
    }
    # A complete generation can outlive an interrupted pointer write.
    $latest = Get-ChildItem -LiteralPath $Cache -Filter ($Key + '-*') -Directory -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -cmatch $pattern -and !($_.Attributes -band [IO.FileAttributes]::ReparsePoint) } |
        Sort-Object CreationTimeUtc -Descending | Select-Object -First 1
    if ($latest) { return $latest.FullName }
    return Join-Path $Cache $Key
}

function Test-CacheRuntime([string]$Directory, [string[]]$ImmutableFiles) {
    if (!(Test-CacheDirectory $Directory)) { return $false }
    try {
        $settings = Get-Item -LiteralPath (Join-Path $Directory 'PotPlayerMini64.ini') -Force
        if ($settings.PSIsContainer -or $settings.Length -le 0 -or
            ($settings.Attributes -band [IO.FileAttributes]::ReparsePoint)) { return $false }
        $record = Get-Item -LiteralPath (Join-Path $Directory 'runtime-integrity.json') -Force
        if ($record.PSIsContainer -or $record.Length -gt 256KB -or
            ($record.Attributes -band [IO.FileAttributes]::ReparsePoint)) { return $false }
        $receipt = Get-Content -LiteralPath $record.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($receipt.schema -ne 1 -or @($receipt.files).Count -ne $ImmutableFiles.Count) { return $false }
        for ($index = 0; $index -lt $ImmutableFiles.Count; $index++) {
            $entry = $receipt.files[$index]
            $fileName = $ImmutableFiles[$index]
            if ($entry.name -cne $fileName -or $entry.sha256 -cnotmatch '^[0-9A-F]{64}$' -or $entry.length -le 0) {
                return $false
            }
            $file = Get-Item -LiteralPath (Join-Path $Directory $fileName) -Force
            if ($file.PSIsContainer -or $file.Length -ne $entry.length -or
                ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                (Get-FileHash -LiteralPath $file.FullName).Hash -cne $entry.sha256) { return $false }
        }
        return $true
    } catch { return $false }
}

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
    if ($libraries.Name -inotcontains 'PotPlayer64.dll') { throw '未找到 PotPlayer64.dll。' }
    $files = @($mini, $defaultSkin) + $libraries
    $immutableFiles = @($mini.Name) + @($libraries | ForEach-Object Name) + @('Skins/FluentGlass.dsf')
    $manifest = Join-Path $PSScriptRoot 'fluent-glass.sha256'
    $recipeHash = (Get-FileHash -LiteralPath $manifest).Hash
    $keyParts = @($installed, $recipeHash) + @($files | ForEach-Object {
        $_.Name + ':' + $_.Length + ':' + $_.LastWriteTimeUtc.Ticks
    })
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $key = [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes(($keyParts -join '|')))).Replace('-','') }
    finally { $sha.Dispose() }

    $cache = [IO.Path]::GetFullPath($CacheRoot)
    $pointer = Join-Path $cache ($key + '.current')
    $runtime = Get-CacheRuntime $cache $key $pointer
    if (Test-CacheRuntime $runtime $immutableFiles) {
        [Console]::Write((Join-Path $runtime 'PotPlayerMini64.exe'))
        exit 0
    }
    if ($CacheOnly) { exit 3 }
    [IO.Directory]::CreateDirectory($cache) | Out-Null
    $mutex = [Threading.Mutex]::new($false, "Local\JuboLive-FluentGlass-$key")
    $held = $false
    try {
        try { $held = $mutex.WaitOne([TimeSpan]::FromSeconds(12)) }
        catch [Threading.AbandonedMutexException] { $held = $true }
        if (-not $held) { throw '另一场皮肤准备尚未完成，请稍后重试。' }
        $runtime = Get-CacheRuntime $cache $key $pointer
        if (!(Test-CacheRuntime $runtime $immutableFiles)) {
            $generation = [Guid]::NewGuid().ToString('N')
            $stage = Join-Path $cache $generation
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
                $settingsPath = Join-Path $built 'PotPlayerMini64.ini'
                $previousSettings = if (Test-CacheDirectory $runtime) {
                    Get-Item -LiteralPath (Join-Path $runtime 'PotPlayerMini64.ini') -Force -ErrorAction SilentlyContinue
                }
                if ($previousSettings -and !$previousSettings.PSIsContainer -and $previousSettings.Length -gt 0 -and
                    !($previousSettings.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                    [IO.File]::Copy($previousSettings.FullName, $settingsPath)
                } else {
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
'@ | Set-Content -LiteralPath $settingsPath -Encoding Unicode
                }
                $rows = @(foreach ($name in $immutableFiles) {
                    $file = Get-Item -LiteralPath (Join-Path $built $name)
                    if ($file.Length -le 0) { throw '定制播放器生成不完整。' }
                    @{name=$name; length=$file.Length; sha256=(Get-FileHash -LiteralPath $file.FullName).Hash}
                })
                @{schema=1; files=$rows} | ConvertTo-Json -Depth 4 |
                    Set-Content -LiteralPath (Join-Path $built 'runtime-integrity.json') -Encoding UTF8

                # Publish complete immutable files together. The previous runtime can still be in use.
                $usePointer = (Test-Path -LiteralPath $runtime) -or (Test-Path -LiteralPath $pointer)
                $destination = if ($usePointer) { Join-Path $cache ($key + '-' + $generation) } else { $runtime }
                [IO.Directory]::Move($built,$destination)
                if ($usePointer) {
                    $next = Join-Path $stage 'next.current'
                    [IO.File]::WriteAllText($next, [IO.Path]::GetFileName($destination))
                    if ([IO.File]::Exists($pointer)) {
                        [IO.File]::Replace($next, $pointer, [System.Management.Automation.Language.NullString]::Value)
                    } else {
                        [IO.File]::Move($next, $pointer)
                    }
                }
                $runtime = $destination
            } finally {
                $resolved = [IO.Path]::GetFullPath($stage)
                if ([IO.Path]::GetDirectoryName($resolved) -eq [IO.Path]::GetFullPath($cache) -and [IO.Path]::GetFileName($resolved) -match '^[0-9a-f]{32}$') {
                    Remove-Item -LiteralPath $resolved -Recurse -Force
                }
            }
        }
        [Console]::Write((Join-Path $runtime 'PotPlayerMini64.exe'))
    } finally {
        if ($held) { $mutex.ReleaseMutex() }
        $mutex.Dispose()
    }
} catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 1
}
