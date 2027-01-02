# Build-Hardened.ps1 —— 编译启动器 → 跑离线加固回归 → 自检（退出码非 0 = 失败）
#
#   pwsh -File .\Build-Hardened.ps1                       # 正常构建，覆盖 .\看直播-mpv.exe
#   pwsh -File .\Build-Hardened.ps1 -Out .\artifacts\test-build\app.exe  # 构建到别处（目标 exe 被『看直播』窗口占用时用）
#
# 2026-09-20：① 编译器改为优先 64 位 csc（32 位 csc 对超大源文件更吃力）；
#             ② 增加 -Out，目标被占用时给人话错误而不是 csc 的 CS0016；
#             ③ 把刚编出的 exe 路径显式传给测试（HardeningTests 支持 --exe）。
param(
    [string]$Out = '',
    # 离线回归的 JSON 报告落点（评估报告 §2：要机器可读的测试摘要，别只留一屏文字）。
    # 不传就只打印；传了就额外得到 passed / failed / skipped / 每条用例的状态与耗时。
    [string]$Report = '',
    [switch]$Headless
)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
& (Join-Path $root 'tests/Test-PotPlayerStyleCache.ps1') -Workspace ([IO.Path]::GetTempPath())
$exe = if ($Out) { [IO.Path]::GetFullPath($Out) } else { Join-Path $root '看直播-mpv.exe' }
# Single SDK pipeline. Keep the apphost and the managed input from one publish.
# Only the standalone launcher goes into the release; tests use the same IL.
. (Join-Path $root 'tools/StableSdk.ps1')
$resolved=Get-JuboSdk
$outDir=Split-Path -Parent $exe
[void][IO.Directory]::CreateDirectory($outDir)
$testExe=Join-Path $outDir 'tests/HardeningTests.exe'
$managed=[IO.Path]::ChangeExtension($exe,'.dll')
$assembly=[IO.Path]::GetFileNameWithoutExtension($exe)
if (Test-Path -LiteralPath $exe -PathType Leaf) {
    try { $probe = [IO.File]::Open($exe, 'Open', 'ReadWrite', 'None'); $probe.Dispose() }
    catch { throw '请先退出聚播，或使用 -Out 写入隔离构建目录。' }
}
$publication=Join-Path $outDir ('obj/publish-'+[guid]::NewGuid().ToString('N'))
Invoke-JuboBuild -Project "$root/live-hub.csproj" -Destination $publication -Publish -Properties @(
    "-p:AssemblyName=$assembly", "-p:JuboTestAssembly=$managed",
    "-p:BaseOutputPath=$outDir/obj/sdk-app/", "-p:BaseIntermediateOutputPath=$outDir/obj/work-app/")
$binary=Join-Path $publication ($assembly+'.exe')
if(!(Test-Path -LiteralPath $binary -PathType Leaf) -or !(Test-Path -LiteralPath $managed -PathType Leaf)){
    throw 'SDK did not produce the application and matching test assembly.'
}
# The login component stays external so the launcher can verify its bytes before loading.
$qr = Join-Path $publication 'lib/zxing.dll'
$qrLock = @((Get-Content "$root/deps.lock.json" -Raw | ConvertFrom-Json).components | Where-Object name -eq 'zxing')
if ($qrLock.Count -ne 1 -or (Get-FileHash -LiteralPath $qr).Hash -ne $qrLock[0].sha256) { throw 'ZXing dependency does not match deps.lock.json.' }
Copy-Item -LiteralPath $binary -Destination $exe -Force
[void][IO.Directory]::CreateDirectory("$outDir/lib")
Copy-Item -LiteralPath $qr -Destination "$outDir/lib/zxing.dll" -Force
Copy-Item -LiteralPath "$root/app.config" -Destination ($exe+'.config') -Force
& "$root/tools/Copy-WebViewAssets.ps1" -SourceRoot $root -Destination $outDir
Copy-Item -LiteralPath "$root/lib/antdui/AntdUI.dll" -Destination "$outDir/AntdUI.dll" -Force
[void][IO.Directory]::CreateDirectory("$outDir/lua")
foreach($script in 'live-title.lua','live-resync.lua'){
    Copy-Item -LiteralPath "$root/$script" -Destination "$outDir/lua/$script" -Force
}
if($outDir -ne $root){
    foreach($entry in 'THIRD_PARTY_NOTICES.md','emoji-sheet.png','emoji-sheet.txt','licenses','assets','fonts','tests/fixtures'){
        $target=Join-Path $outDir $entry
        [void][IO.Directory]::CreateDirectory((Split-Path -Parent $target))
        $sourcePath=Join-Path $root $entry
        if(Test-Path -LiteralPath $sourcePath -PathType Container){
            [void][IO.Directory]::CreateDirectory($target)
            Get-ChildItem -LiteralPath $sourcePath -Force | Copy-Item -Destination $target -Recurse -Force
        }else{Copy-Item -LiteralPath $sourcePath -Destination $target -Force}
    }
}
Invoke-JuboBuild -Project "$root/tests/HardeningTests.csproj" -Destination (Split-Path $testExe) -Properties @(
    "-p:BaseOutputPath=$outDir/obj/sdk-tests/", "-p:BaseIntermediateOutputPath=$outDir/obj/work-tests/")
# A WinExe must have an explicit pipeline to make non-interactive PowerShell
# wait for the process and capture its output.
$runtimeBytes = (& $exe --runtime-info | Out-String).Trim()
if ($LASTEXITCODE -or !$runtimeBytes -or $runtimeBytes -match '[^\x20-\x7e]') { throw 'Invalid machine-readable runtime response.' }
$runtime=$runtimeBytes | ConvertFrom-Json
if ($LASTEXITCODE -or $runtime.product -cne '聚播（Jubo Live）' -or $runtime.target -cne ('.NETCoreApp,Version=v'+$resolved.Version.Major+'.0') -or $runtime.architecture -ne 'X64'){
    throw 'The published runtime differs from the selected SDK target.'
}
Write-Output ('SDK build ready: '+$runtime.version+' · '+$runtime.target+' · Windows x64')
# 离线回归（2026-09-27 改造，评估报告 §2）：
#   · 完整输出**同时**落一份日志 —— 原来只打印构建输出最后 6 行，第一次跑连失败项都看不见；
#   · --src 把源码根显式传给测试（-Out 到别处时，扫源码的用例不会再误报「空转」）；
#   · 失败时把**第一条 FAIL / 失败用例名 / 完整日志路径**顶到最前面。
$logDir = Join-Path $outDir 'runtime\logs'
New-Item -ItemType Directory -Force -Path $logDir | Out-Null
$logPath = Join-Path $logDir ('offline-tests-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '.log')
$testArgs = @('--exe', $exe, '--src', $root)
if ($Headless) { $testArgs += '--headless' }
if ($Report) { $testArgs += @('--report', $Report) }
. (Join-Path $root 'tools/Invoke-BoundedProcess.ps1')
# 2026-10-22：离线回归新增「布局/首页会话」用例后，交互式桌面 UI 用例的完整套件耗时接近旧上限。
# 240s 会在末尾把测试宿主 kill 掉（没有 tests.json），因此放宽到 480s；超时仍是硬失败，不掩盖卡死。
Invoke-BoundedProcess -FilePath $testExe -Arguments ($testArgs + @('--verbose')) -Log $logPath -TimeoutSeconds 480
$testOut = @(Get-Content -LiteralPath $logPath -Encoding utf8)
$testOut | ForEach-Object { Write-Output $_ }
Write-Output ('离线测试日志： ' + $logPath)

& (Join-Path $root 'tests\Test-PackageCredentials.ps1')
& (Join-Path $root 'tests\Test-ReleaseAssets.ps1')

Invoke-BoundedProcess -FilePath $exe -Arguments @('--self-test') -Log (Join-Path $logDir 'selftest-process.log') -TimeoutSeconds 30
$updateFixture = Join-Path ([IO.Path]::GetTempPath()) ('livehub-update-startup-' + [guid]::NewGuid().ToString('N'))
& (Join-Path $root 'tests/Test-UpdateStartup.ps1') -Source $root -Launcher $exe -Workspace $updateFixture
Write-Output '开发版编译、离线测试、自检均通过。'
