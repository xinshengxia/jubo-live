# Rebuild bundled source in isolation; replace the launcher only after validation.
param([string]$Workspace = '')
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $Workspace) { $Workspace = Join-Path $env:TEMP ('livehub-rebuild-' + [guid]::NewGuid().ToString('N')) }
if (Test-Path -LiteralPath $Workspace) { throw 'Rebuild workspace must be new' }
$sourceView = Join-Path $Workspace 'source'
$output = Join-Path $Workspace 'output'
New-Item -ItemType Directory -Path $sourceView,$output -Force | Out-Null
. (Join-Path $root 'tools/Invoke-BoundedProcess.ps1')
. (Join-Path $root 'tools/StableSdk.ps1')
foreach($file in 'live-hub.csproj','Directory.Build.props','global.json'){
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $file) -Destination $sourceView
}
foreach($file in 'app.manifest','app.ico','app.config','build-info.cs'){
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $file) -Destination $sourceView
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'live-hub-v2.cs') -Destination $sourceView
foreach ($name in @('live-title.lua','live-resync.lua')) {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $name) -Destination $sourceView
}
New-Item -ItemType Directory -Path (Join-Path $sourceView 'tests') -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $root 'tests/fixtures') -Destination (Join-Path $sourceView 'tests') -Recurse
foreach ($directory in Get-ChildItem -LiteralPath $PSScriptRoot -Directory) {
    $code = @(Get-ChildItem -LiteralPath $directory.FullName -Filter '*.cs' -File)
    if (-not $code.Count) { continue }
    $to = Join-Path $sourceView ('src/' + $directory.Name)
    New-Item -ItemType Directory -Path $to -Force | Out-Null
    foreach ($file in $code) { Copy-Item -LiteralPath $file.FullName -Destination $to }
}
# assets 随重建输出一起带走：包内 OpenAL 配置是 mpv 起播的必需资源。
foreach ($asset in @('fonts','lib','licenses','assets','tests','emoji-sheet.png','emoji-sheet.txt','THIRD_PARTY_NOTICES.md','live-title.lua')) {
    Copy-Item -LiteralPath (Join-Path $root $asset) -Destination $output -Recurse
}
& (Join-Path $root 'tools/New-OfflineLayout.ps1') -Source $sourceView -Destination $output -ToolsOnly
& (Join-Path $root 'tools/Copy-WebViewAssets.ps1') -SourceRoot $root -Destination $output
$exe = Join-Path $output '看直播.exe'
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'app.config') -Destination ($exe + '.config')
$antdDll = Join-Path $root 'lib/antdui/AntdUI.dll'
if (-not (Test-Path -LiteralPath $antdDll -PathType Leaf)) { throw "缺少 AntdUI.dll：$antdDll（安装包应带 lib/antdui 副本）" }
Copy-Item -LiteralPath $antdDll -Destination (Join-Path $output 'AntdUI.dll') -Force
Copy-Item -LiteralPath (Join-Path $root 'lib') -Destination $sourceView -Recurse
Copy-Item -LiteralPath (Join-Path $root 'tests/HardeningTests.csproj') -Destination (Join-Path $sourceView 'tests') -ErrorAction Stop
Get-ChildItem -LiteralPath (Join-Path $root 'tests') -File -Filter '*.cs' | Copy-Item -Destination (Join-Path $sourceView 'tests')
Invoke-JuboBuild -Project "$sourceView/live-hub.csproj" -Destination $output -Publish -Properties @('-p:BundledBuild=true',"-p:JuboTestAssembly=$output/看直播.dll")
Invoke-JuboBuild -Project "$sourceView/tests/HardeningTests.csproj" -Destination "$output/tests"
$testExe = Join-Path $output 'tests/HardeningTests.exe'
Invoke-BoundedProcess -FilePath $testExe -Arguments @('--exe',$exe,'--src',$sourceView,'--report',(Join-Path $Workspace 'tests.json')) -Log (Join-Path $Workspace 'tests.log') -TimeoutSeconds 480
Invoke-BoundedProcess -FilePath $exe -Arguments @('--self-test') -Log (Join-Path $Workspace 'selftest.log') -TimeoutSeconds 30
$target = Join-Path $root '看直播.exe'
$probe = [IO.File]::Open($target,'Open','ReadWrite','None'); $probe.Dispose()
$backup = Join-Path $Workspace 'previous-launcher'
New-Item -ItemType Directory -Path $backup | Out-Null
Copy-Item -LiteralPath $target,($target + '.config') -Destination $backup
try {
    Copy-Item -LiteralPath $exe -Destination $target -Force
    Copy-Item -LiteralPath ($exe + '.config') -Destination ($target + '.config') -Force
} catch {
    Copy-Item -LiteralPath (Join-Path $backup '看直播.exe'),(Join-Path $backup '看直播.exe.config') -Destination $root -Force
    throw
}
Write-Output 'PASS: bundled source build, offline regression and self-test; personal data preserved'
