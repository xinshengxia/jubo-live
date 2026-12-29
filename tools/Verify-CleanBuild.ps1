# Verify one clean stable-SDK publish, with isolated offline tests.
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
    if (!$env:NUGET_PACKAGES) { $env:NUGET_PACKAGES = Join-Path $Workspace 'nuget-packages' }
    New-Item -ItemType Directory -Force -Path $env:TEMP | Out-Null
    Set-Content -LiteralPath (Join-Path $Workspace 'verification-stage.txt') -Value 'clone' -Encoding ascii
    & git clone --quiet --no-local $Repo $checkout
    if ($LASTEXITCODE -ne 0) { throw 'Git 克隆失败' }
    $head = (& git -C $checkout rev-parse HEAD).Trim()
    if ($LASTEXITCODE -ne 0 -or $head -notmatch '^[a-f0-9]{40}$') { throw '无法取得检出 commit' }
    $sdkExe=Join-Path $sdk '看直播-mpv.exe'
    & "$checkout/tools/New-OfflineLayout.ps1" -Source $checkout -Destination $sdk -ToolsOnly
    Set-Content -LiteralPath "$Workspace/verification-stage.txt" -Value 'sdk-publish-and-tests' -Encoding ascii
    $arguments=@('-NoProfile','-File',"$checkout/Build-Hardened.ps1",'-Out',$sdkExe,'-Report',"$Workspace/sdk-tests.json")
    if ($Headless) { $arguments += '--headless' }
    Invoke-BoundedProcess -FilePath 'pwsh' -Arguments $arguments -Log "$Workspace/sdk-build.log" -TimeoutSeconds 900
    Set-Content -LiteralPath (Join-Path $Workspace 'verification-stage.txt') -Value 'privacy' -Encoding ascii
    & (Join-Path $checkout 'tests/Test-PublishPrivacy.ps1') -Source $checkout -Workspace (Join-Path $Workspace 'privacy-cases')
    Set-Content -LiteralPath (Join-Path $Workspace 'verification-stage.txt') -Value 'evidence' -Encoding ascii
    $sdkVersion = (Get-Item -LiteralPath $sdkExe).VersionInfo.ProductVersion
    if ($sdkVersion -match 'dirty|nogit' -or !$sdkVersion.Contains($head.Substring(0,12))) { throw 'Build does not match clean source.' }
    $runtime = & $sdkExe --runtime-info | ConvertFrom-Json
    if ($LASTEXITCODE -or $runtime.target -notmatch '^\.NETCoreApp,Version=v\d+\.0$') {throw 'Unexpected runtime.'}
    $sourceFiles = @(& git -c core.quotepath=false -C $checkout ls-files)
    $sources = @($sourceFiles | Sort-Object | ForEach-Object { [ordered]@{ path = $_; sha256 = (Get-FileHash -LiteralPath (Join-Path $checkout $_) -Algorithm SHA256).Hash } })
    $manifest = [ordered]@{
        schemaVersion = 1; commit = $head; buildId = $sdkVersion; target = $runtime.target; verifiedUtc = [DateTime]::UtcNow.ToString('o')
        mode = 'offline'; toolBinaries = 'synthetic placeholders; NOT a playback package'
        onlinePlatforms = 'unverified'; guiDesktopAndDpi = 'unverified'
        sources = $sources
        artifacts = @(@{ path = $sdkExe; sha256 = (Get-FileHash -LiteralPath $sdkExe -Algorithm SHA256).Hash })
        tests = @((Get-Content -LiteralPath (Join-Path $Workspace 'sdk-tests.json') -Raw | ConvertFrom-Json).totals)
    }
    $manifest | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath (Join-Path $Workspace 'verification-manifest.json') -Encoding utf8
    foreach ($path in @('sdk')) {
        $result = Get-Content -LiteralPath (Join-Path $Workspace ($path + '-tests.json')) -Raw | ConvertFrom-Json
        Write-Output ('TEST-RESULT ' + $path + ' ' + ($result.totals | ConvertTo-Json -Compress))
        foreach ($case in $result.tests | Where-Object status -EQ 'skipped') { Write-Output ('UNVERIFIED ' + $case.name + ': ' + $case.message) }
    }
    Set-Content -LiteralPath (Join-Path $Workspace 'verification-stage.txt') -Value 'passed' -Encoding ascii
    Write-Output "稳定版 SDK 干净构建和离线回归通过。commit=$head BUILD=$sdkVersion"
    Write-Output "证据目录：$Workspace"
} finally {
    $env:TEMP = $previousTemp; $env:TMP = $previousTmp
    $env:DOTNET_CLI_HOME = $previousCli; $env:NUGET_PACKAGES = $previousPackages
    try { [Console]::OutputEncoding = $previousConsoleEncoding } catch { }
}
