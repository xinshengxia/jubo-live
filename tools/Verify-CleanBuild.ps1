# 两条 net48 构建路径的纯离线干净检出验收。保留全部证据，不删除目录。
param(
    [string]$Repo = (Split-Path -Parent $PSScriptRoot),
    [string]$Workspace = '',
    [switch]$KeepTemp,
    [switch]$Headless
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Invoke-BoundedProcess.ps1')
if (-not $Workspace) { $Workspace = Join-Path (Split-Path -Parent $Repo) ('livehub-cleancheck-' + [guid]::NewGuid().ToString('N')) }
$Workspace = [IO.Path]::GetFullPath($Workspace)
if (Test-Path -LiteralPath $Workspace) { throw "验收目录必须是新目录：$Workspace" }
New-Item -ItemType Directory -Path $Workspace | Out-Null
$checkout = Join-Path $Workspace 'checkout'
$legacy = Join-Path $Workspace 'legacy-output'
$sdk = Join-Path $Workspace 'sdk-output'
$previousTemp = $env:TEMP; $previousTmp = $env:TMP
$previousCli = $env:DOTNET_CLI_HOME; $previousPackages = $env:NUGET_PACKAGES
# Git emits UTF-8 paths; PowerShell decodes native output with the console
# encoding (GBK on this host), which corrupts non-ASCII tracked names.
$previousConsoleEncoding = [Console]::OutputEncoding
try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }
try {
    $env:TEMP = $env:TMP = Join-Path $Workspace 'temp'
    $env:DOTNET_CLI_HOME = Join-Path $Workspace 'dotnet-home'
    $env:NUGET_PACKAGES = Join-Path $Workspace 'nuget-packages'
    $emptySource = Join-Path $Workspace 'empty-nuget-source'
    New-Item -ItemType Directory -Force -Path $env:TEMP, $emptySource | Out-Null
    Set-Content -LiteralPath (Join-Path $Workspace 'verification-stage.txt') -Value 'clone' -Encoding ascii
    & git clone --quiet --no-local $Repo $checkout
    if ($LASTEXITCODE -ne 0) { throw 'Git 克隆失败' }
    $head = (& git -C $checkout rev-parse HEAD).Trim()
    if ($LASTEXITCODE -ne 0 -or $head -notmatch '^[a-f0-9]{40}$') { throw '无法取得检出 commit' }
    foreach ($layout in @($legacy, $sdk)) { & (Join-Path $checkout 'tools\New-OfflineLayout.ps1') -Source $checkout -Destination $layout -ToolsOnly }
    $legacyExe = Join-Path $legacy '看直播-mpv.exe'
    Set-Content -LiteralPath (Join-Path $Workspace 'verification-stage.txt') -Value 'legacy' -Encoding ascii
    $legacyArguments = @('-NoProfile','-File',(Join-Path $checkout 'Build-Hardened.ps1'),'-Out',$legacyExe,'-Report',(Join-Path $Workspace 'legacy-tests.json'))
    if ($Headless) { $legacyArguments += '-Headless' }
    # Build-Hardened already bounds the test process to 480 seconds. Allow time
    # outside that guard for compilation, packaged assets and startup recovery.
    $testTimeoutSeconds = 480
    $buildOverheadSeconds = 240
    Invoke-BoundedProcess -FilePath 'pwsh' -Arguments $legacyArguments -Log (Join-Path $Workspace 'legacy-build.log') -TimeoutSeconds ($testTimeoutSeconds + $buildOverheadSeconds)
    Set-Content -LiteralPath (Join-Path $Workspace 'verification-stage.txt') -Value 'sdk-build' -Encoding ascii
    Invoke-BoundedProcess -FilePath 'dotnet' -Arguments @('build',(Join-Path $checkout 'live-hub.csproj'),'-c','Release',"-p:OutputPath=$sdk\",'-p:AppendTargetFrameworkToOutputPath=false',"-p:RestoreSources=$emptySource") -Log (Join-Path $Workspace 'sdk-build.log') -TimeoutSeconds 180
    Set-Content -LiteralPath (Join-Path $Workspace 'verification-stage.txt') -Value 'sdk-tests' -Encoding ascii
    $sdkExe = Join-Path $sdk '看直播-mpv.exe'
    $sdkArguments = @('--exe',$sdkExe,'--src',$checkout,'--report',(Join-Path $Workspace 'sdk-tests.json'))
    if ($Headless) { $sdkArguments += '--headless' }
    Invoke-BoundedProcess -FilePath (Join-Path $legacy 'tests\HardeningTests.exe') -Arguments $sdkArguments -Log (Join-Path $Workspace 'sdk-tests.log') -TimeoutSeconds $testTimeoutSeconds
    Invoke-BoundedProcess -FilePath $sdkExe -Arguments @('--self-test') -Log (Join-Path $Workspace 'sdk-selftest.log') -TimeoutSeconds 30
    & (Join-Path $checkout 'tests/Test-UpdateStartup.ps1') -Source $checkout -Launcher $sdkExe -Workspace (Join-Path $Workspace 'sdk-update-startup')
    Set-Content -LiteralPath (Join-Path $Workspace 'verification-stage.txt') -Value 'privacy' -Encoding ascii
    & (Join-Path $checkout 'tests/Test-PublishPrivacy.ps1') -Source $checkout -Workspace (Join-Path $Workspace 'privacy-cases')
    Set-Content -LiteralPath (Join-Path $Workspace 'verification-stage.txt') -Value 'evidence' -Encoding ascii
    $legacyVersion = (Get-Item -LiteralPath $legacyExe).VersionInfo.ProductVersion
    $sdkVersion = (Get-Item -LiteralPath $sdkExe).VersionInfo.ProductVersion
    if ($legacyVersion -ne $sdkVersion -or $legacyVersion -match 'dirty|nogit' -or -not $legacyVersion.Contains($head.Substring(0,12))) { throw '两条路径的版本不匹配或来源不可追踪' }
    $sourceFiles = @(& git -c core.quotepath=false -C $checkout ls-files)
    $sources = @($sourceFiles | Sort-Object | ForEach-Object { [ordered]@{ path = $_; sha256 = (Get-FileHash -LiteralPath (Join-Path $checkout $_) -Algorithm SHA256).Hash } })
    $manifest = [ordered]@{
        schemaVersion = 1; commit = $head; buildId = $legacyVersion; verifiedUtc = [DateTime]::UtcNow.ToString('o')
        mode = 'offline'; toolBinaries = 'synthetic placeholders; NOT a playback package'
        onlinePlatforms = 'unverified'; guiDesktopAndDpi = 'unverified'
        sources = $sources
        artifacts = @(@{ path = $legacyExe; sha256 = (Get-FileHash -LiteralPath $legacyExe -Algorithm SHA256).Hash }, @{ path = $sdkExe; sha256 = (Get-FileHash -LiteralPath $sdkExe -Algorithm SHA256).Hash })
        tests = @((Get-Content -LiteralPath (Join-Path $Workspace 'legacy-tests.json') -Raw | ConvertFrom-Json).totals, (Get-Content -LiteralPath (Join-Path $Workspace 'sdk-tests.json') -Raw | ConvertFrom-Json).totals)
    }
    $manifest | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath (Join-Path $Workspace 'verification-manifest.json') -Encoding utf8
    foreach ($path in @('legacy','sdk')) {
        $result = Get-Content -LiteralPath (Join-Path $Workspace ($path + '-tests.json')) -Raw | ConvertFrom-Json
        Write-Output ('TEST-RESULT ' + $path + ' ' + ($result.totals | ConvertTo-Json -Compress))
        foreach ($case in $result.tests | Where-Object status -EQ 'skipped') { Write-Output ('UNVERIFIED ' + $case.name + ': ' + $case.message) }
    }
    Set-Content -LiteralPath (Join-Path $Workspace 'verification-stage.txt') -Value 'passed' -Encoding ascii
    Write-Output "两条干净构建和离线回归通过。commit=$head BUILD=$legacyVersion"
    Write-Output "证据目录：$Workspace"
} finally {
    $env:TEMP = $previousTemp; $env:TMP = $previousTmp
    $env:DOTNET_CLI_HOME = $previousCli; $env:NUGET_PACKAGES = $previousPackages
    try { [Console]::OutputEncoding = $previousConsoleEncoding } catch { }
}
