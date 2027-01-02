# 从源码构建

在 Windows x64 上使用 **PowerShell 7 和当前稳定版 .NET SDK**（10 或更新版本）。不依赖系统旧编译器、.NET Framework 开发包或 Visual Studio。构建脚本在本机已安装的 SDK 中选择最高稳定版本，忽略预览版。GitHub Actions 从微软发布清单选取最新受支持的稳定版。运行目标由所选 SDK 主版本决定，编译器使用该 SDK 对应的最新正式 C# 语言版本。

用户只需完整解压发布包。两种包都内置 Windows x64 的 .NET 核心与桌面运行时，无需单独安装 .NET。程序启动时可能将原生依赖解包至当前用户的临时目录。完整包额外自带 mpv。

首次构建需要从 NuGet 恢复官方运行时包。缓存就绪后，离线测试使用合成数据，不需要平台账号。发布前按实际运行时核对 MIT 原文与第三方声明。若内容有变，先在上游包和仓库核实，更新原文及 `licenses/SOURCES.json`，再运行发布检查。

```powershell
pwsh -NoProfile -File Build-Hardened.ps1 -Out .\artifacts\local\看直播.exe
pwsh -NoProfile -File tools\Verify-CleanBuild.ps1 -Workspace .\artifacts\clean-check
```

要验证未提交的修改，使用第一条命令并保留独立输出目录。第二条命令从本地 Git 提交重新检出源码，适合检查已提交版本。

扫码登录在运行时校验并加载 `lib/zxing.dll`。常规构建从 `vendor/ZXing.Net/net7.0/zxing.dll` 复制该文件，便携版附带的源码直接使用包内副本。如果源码目录里同时有旧版安装，请保留它正在使用的 `lib/zxing.dll`。WebView2 的 Core 和 WinForms 取自同一版官方 SDK 的 `lib_manual/netcoreapp3.0` 目录，原生加载器按架构分开校验。

目录约定：`src/` 应用与弹幕源码、`tests/` 离线用例（无网络、可重复跑）、`tools/` 构建与发布脚本、`lib/` 与 `fonts/` 随包资源、`licenses/` 第三方许可原文。外部依赖（mpv、yt-dlp、ZXing.Net、WebView2 SDK 等）的版本与哈希由 `deps.lock.json` 锁定。
依赖目录通过 `-DependencyRoot` 或 `LIVEHUB_DEPENDENCY_ROOT` 指定，仅在本机构建时使用，不写入公开锁文件或发布清单。打包前和打包后执行隐私检查；发布包只使用面向用户的说明文档。

构建、发布版本以已提交的 `VERSION` 为准；正式交付从干净 HEAD 构建，build ID 保留真实 commit。主程序和测试宿主使用同一个 SDK。产品只发布一次，测试宿主加载同一份托管输入，独立启动、回退与界面检查调用实际 EXE。超时按失败处理。离线回归不代表真实平台播放和桌面交互已验证。

托管 CI 显式使用 `-Headless`，原生窗口布局/DPI 用例会标为跳过，并在日志列出数量和原因；CI 通过不能替代桌面验收。正式发布默认仍执行本机完整回归和隐藏界面检查。

需要保持前台不受干扰时，发布脚本也可显式使用 `-Headless`：清单会记录原生桌面用例的跳过数量与原因，最终包仍执行隐藏控件检查。此模式不代表原生换屏、鼠标操作或长期观感已经验收。

自用更新与公开发布使用不同入口：

- `Build-Portable.ps1` 更新已有安装，必须显式传入 `-Package`、全新 `-Workspace`、安装目录之外的全新 `-Backup` 和普通 x64 播放器目录 `-MpvDirectory`。先隔离构建验收，再备份并覆盖受控程序文件；保留配置、收藏、历史、Cookie 和 profile，失败时回退文件。
- `tools/Prepare-PublishDependencies.ps1 -Source .\vendor\reference -MpvDirectory .\vendor\mpv-x64 -Out .\artifacts\dependencies` 只把哈希匹配的必要依赖复制到全新目录，不复制个人数据或 PotPlayer。目录参数仅为示例；输入必须具有依赖锁要求的布局与内容。
- `tools/Publish-Release.ps1 -Variant full -DependencyRoot .\artifacts\dependencies -Out .\artifacts\release-full` 生成公开包；lite 同理使用 `-Variant lite` 与独立输出目录。凭据剥离只作用于全新发布 staging。
- 提交和上传前分别检查实际源码、提交范围与身份、最终 ZIP 及嵌套内容、清单、二进制字符串、许可和 CI 日志。候选人工复核；未解决或未覆盖时不上传。ZIP 文件变更后重新生成清单与 SHA-256。附件名为 `jubo-live-<版本>-win-x64-<full|lite>.zip` 和同名 `.zip.sha256`，显示标签留空。

中转测试会并行运行八个独立回环客户端，每路模拟上游掉线并核对恢复后的视频帧。合成数据用于验证恢复逻辑，无法说明实际平台可用性或长时间音画同步。

## 快速验证长播边界

常规离线测试会检查两版共用的房间输入、清晰度、起播、弹幕及延迟向量，见 [player-parity.txt](../tests/fixtures/player-parity.txt)。修改行为时同步更新两仓向量和实现。另用实际时间线连续处理 216 万个合成音视频标签，以媒体时间覆盖八小时，包含 180 次上游时钟重置。播放监控另用模拟单调时钟验证停滞、恢复、主动暂停与定位。

需要验证实际字节数时，在隔离检出中运行以下命令。通过本地环回地址发送超过 8 GiB 的合成流，不保留媒体文件。客户端中途停止读取 13 秒，用于区分播放器阻塞与上游断流。

~~~powershell
$env:JUBO_TEST_RELAY_VOLUME = '1'
try {
    & .\tests\HardeningTests.exe --exe .\看直播-mpv.exe --src . --filter 大流量分块 --verbose
    if ($LASTEXITCODE) { throw '中转测试未通过' }
} finally {
    Remove-Item Env:JUBO_TEST_RELAY_VOLUME
}
~~~

以上步骤针对时间线、流量计数和故障恢复，不能证明网络、账号、硬件驱动和资源占用在真实八小时内都没有异常。


## 发版前检查

运行 `tools/Test-Showcase.ps1` 核对品牌、演示时长和用户指南，指定 `-OtherRepo` 可以比对两仓共用样例。按 `docs/showcase/review.json` 所列输入核实受影响的页面。界面变化后使用合成房间更新素材，未改变画面时复核后更新对应输入摘要。发布目录内的相对链接可以用 `-PackageRoot` 再检查。

`--version` 显示品牌和程序版本。`--runtime-info` 显示目标和实际运行时，不读取个人配置。
