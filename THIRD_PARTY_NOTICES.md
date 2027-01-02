# 第三方来源与许可声明

本程序随包分发或调用了下列第三方组件。完整版权与许可原文保存在仓库的 `licenses/` 目录，并随源码、构建输出和发布包一起分发。

## Windows 自包含运行时

聚播 C# 版由稳定版 .NET SDK 构建。Windows x64 运行包内嵌 Microsoft.NETCore.App 和 Microsoft.WindowsDesktop.App 运行库，不分发 SDK。运行库来自 Microsoft 发布的 NuGet 运行时包，版权归 .NET Foundation 及贡献者。适用 MIT 许可和各第三方组件的声明。使用范围包括 WinForms、WPF 图像解码、System.Text.Json 和平台数据保护。

- [.NET Runtime 许可](licenses/dotnet-runtime-LICENSE.txt) · [第三方声明](licenses/dotnet-runtime-NOTICES.txt)
- [Windows Desktop 许可](licenses/dotnet-win-LICENSE.txt) · [来源与原文字节摘要](licenses/SOURCES.json)
- 原文核对基线为[上游源码](https://github.com/dotnet/dotnet/tree/d203efbcc95e6e682202de9bfe890a1bfd20a3f9)对应运行包。每次发版按实际运行时重新比较原文，具体运行时版本见包内清单。

## 同系列项目

[聚播 Rust 1.1.20](https://github.com/xinshengxia/jubo-live-rust/tree/11b71fef668af7322fd46f201524dd657645e387) 由 xinshengxia 与贡献者维护，采用 GPL-3.0。C# 版在 `live-resync.lua`、`assets/playback/session-metrics.lua` 和 `src/App/` 适配了进度丢失恢复、会话监测、中转与 PotPlayer 恢复策略。另从该版适配了直播追赶控制、启动关键帧选择和 tests/live_edge.lua 测试。超宽弹幕按相同目标在 DirectComposition 中独立实现。见[许可原文](licenses/jubo-live-rust-GPL-3.0.txt)和 `licenses/SOURCES.json`。

## 可选播放器外观

- **ModernZ v0.3.3** 由 Samillion 和贡献者维护，继承 mpv OSC、ModernX 等项目的工作。随包提供 LGPL-2.1 Lua 源码、语言文件和专用图标字体。字体包含 Google Material Symbols（Apache-2.0）与 Microsoft Fluent System Icons（MIT）图形。署名、许可原文与上游说明位于 `licenses/player-styles/ModernZ/`。[ModernZ](https://github.com/Samillion/ModernZ)
- **thumbfast** 基于 po5/thumbfast，随包提供 MPL-2.0 修改版 Lua 源码。修改包括网络取帧、会话磁盘缓存、重试和按本次选用的播放器启动取帧进程。许可见 `licenses/player-styles/thumbfast/MPL-2.0.txt`，可修改的源码位于 `assets/player-styles/mpv/scripts/thumbfast.lua`。[thumbfast](https://github.com/po5/thumbfast)
- **Fluent Glass** 生成器、Glass Orbit 图案与原创素材使用 MIT 许可，定制版调整了橙色进度条、黑色底栏、标题栏与本机准备流程。Lucide 0.468.0 图标使用 ISC 许可，源自 Feather 的部分保留 Cole Bemis 署名，完整 MIT 原文见 [Feather 许可证](licenses/player-styles/Feather-MIT.txt)。原创素材、预渲染资源与许可位于 `assets/player-styles/fluent-glass/`。应用离线读取已安装的 PotPlayer 默认资源并准备独立运行副本，无需安装 Python。[Fluent Glass](https://github.com/Elysia4319/potplayer-fluent-glass) · [Lucide](https://lucide.dev/license)

固定来源版本与内容哈希记录在 `licenses/SOURCES.json` 的 `player_styles` 字段中。

外观资源和准备脚本沿用 jubo-live-rust 1.0.13，来源快照及校验值见 licenses/SOURCES.json。

## 随包分发的组件

2026-10-22 的查询页分组、输入框和更多弹幕设置调整未新增外部图标、字体或运行库；继续使用下列固定版本及随包原始许可材料。

侧栏工作台、收藏卡片、历史双播放器操作和本地数据窗口使用本项目的 WinForms / GDI+ 控件；主窗口的按钮、输入框、下拉选择、标签页和状态标签使用 [AntdUI 2.4.15](https://www.nuget.org/packages/AntdUI/2.4.15) 的 `net10.0-windows7.0` 程序集。没有引入 ReaLTaiizor、Krypton 或 Lucide 运行库、源码或素材；界面仍使用随包字体，许可原文随 `fonts/`、`licenses/` 携带。界面选型研究和网页预览不作为实际分发依赖。

| 组件 | 用途 | 许可 |
| --- | --- | --- |
| [mpv](https://mpv.io/) | 默认播放器（仅 `full` 包内置） | GPLv2+ / LGPLv2.1+，原文见 `licenses/mpv-LICENSE.GPL.txt`、`licenses/mpv-LICENSE.LGPL.txt` |
| [yt-dlp](https://github.com/yt-dlp/yt-dlp) | 用户单独配置的 B站取流解析器 | 原文见 `licenses/yt-dlp-LICENSE.txt`、`licenses/yt-dlp-THIRD_PARTY_LICENSES.txt` |
| [ZXing.Net](https://github.com/micjahn/ZXing.Net) · [0.16.9](https://www.nuget.org/packages/ZXing.Net/0.16.9) | 使用 `net7.0` 的像素输出生成 B 站登录二维码 | Apache-2.0，原文见 `licenses/ZXing.Net-COPYING.txt` |
| [WebView2 SDK](https://www.nuget.org/packages/Microsoft.Web.WebView2/1.0.4258.31) | 抖音网页辅助使用 `lib_manual/netcoreapp3.0` 的 Core 和 WinForms 程序集，以及原生加载器 | BSD-3-Clause，原文见 `licenses/WebView2-SDK-LICENSE.txt`、`licenses/WebView2-SDK-NOTICE.txt` |
| [AntdUI](https://github.com/AntdUI/AntdUI) | 主窗口按钮、输入、下拉选择、标签页与状态标签 | Apache-2.0，原文见 `licenses/AntdUI-LICENSE.txt` |
| 字体资源（`fonts/`） | 弹幕渲染所用字形 | 原文见 `fonts/LICENSE.txt` |

**PotPlayer 不在其中**：它是专有免费软件，其许可不允许再分发。本程序支持调用它，但需要用户自行安装并在界面里指定路径。

### 弹幕表情字形

彩色表情使用 [Noto Color Emoji 2.057](https://github.com/googlefonts/noto-emoji/tree/99701e07d3d1fe1bdbcdb14964547f0fd592966f/2D/fonts) 的字形，Copyright 2022 Google Inc.。包内分发渲染后的图集与码点映射。字体适用 SIL Open Font License 1.1，原文见 `licenses/NotoColorEmoji-LICENSE.txt`。字体、图集、清单和许可的摘要见 `licenses/SOURCES.json` 中的 `emojiAtlas`。

图集和离线生成工具沿用同一项目的 [GPL-3.0 源码快照](https://github.com/xinshengxia/jubo-live-rust/tree/0a3352a0d461d6f826676601e9235089a8303840)，作者为 xinshengxia 及贡献者，原始许可见 `licenses/jubo-live-rust-GPL-3.0.txt`。本程序直接加载包内的 `emoji-sheet.png` 和 `emoji-sheet.txt`。

## 算法与数据的参考来源

弹幕的接收、协议解析、重连与渲染都在本项目源码中用 C# 实现，不加载任何第三方弹幕客户端程序或弹幕 DLL。部分协议实现与查表参考了下列开源项目，并按各自许可保留了版权与许可原文：

| 项目 | 参考范围 | 许可 |
| --- | --- | --- |
| [blivedm](https://github.com/xfgryujk/blivedm) | B站弹幕、SC、礼物与互动等事件的协议字段与消息模型，包括新版 protobuf 字段编号；未移植 Python 解析代码 | MIT，原文见 `licenses/blivedm-LICENSE.txt` |
| [BrotliSharpLib](https://github.com/master131/BrotliSharpLib) | B站弹幕 `protover=3`（brotli）的解码子集（`src/Brotli/`，vendored；本地只取解码路径并加有界封层与补丁） | MIT，原文见 `licenses/BrotliSharpLib-LICENSE.txt`、`licenses/brotli-reference-LICENSE.txt` |
| [douyinLive](https://github.com/jwwsjlm/douyinLive) | 抖音 WebSocket 签名实现（适配为 C#） | MIT，原文见 `licenses/douyinLive-LICENSE.txt` |
| [libwebp](https://github.com/webmproject/libwebp) | WebP 无损（VP8L）解码与查表 | BSD 三条款及上游专利授权，原文见 `licenses/libwebp-COPYING.txt`、`licenses/libwebp-PATENTS.txt` |
| [AllLive](https://github.com/xiaoyaocz/AllLive) | 斗鱼弹幕颜色调色表 | MIT，原文见 `licenses/AllLive-LICENSE.txt` |

各参考项目的版权归其原作者所有，随本项目保留原始许可文本。`licenses/SOURCES.json` 记录了上述许可文本的来源快照。

合并后放大、归一化选项及拥挤回退的产品行为参考 [xmcp/pakku.js](https://github.com/xmcp/pakku.js)（作者 xmcp，GPLv3）。本项目另行实现五档放大上限、计数占位和实时碰撞检查，没有移植该扩展的源码、JS/WASM、相似度引擎、公式实现、数据或素材。它不是运行依赖；此项记录产品行为研究来源，不将其代码许可扩大到平台媒体内容。

## 本项目自身的许可

本项目自身采用 **GNU General Public License v3.0**（原文见 [LICENSE](LICENSE)）：可以自由使用、修改、再分发，但再分发衍生作品时必须同样以 GPL-3.0 授权，并提供对应源码。

上表中的第三方组件与参考项目各自保留其原始许可，GPL-3.0 不改变这些条款。本项目二进制的对应源码在本仓库，随包分发的 mpv 等第三方组件的源码见各自上游项目。

## full 包的 mpv 运行时

full 包内置 [shinchiro 20261210](https://github.com/shinchiro/mpv-winbuild-cmake/releases/tag/20261210) 的普通 x86_64 构建，源代码见 [mpv afd386480c](https://github.com/mpv-player/mpv/tree/afd386480c27e8556e9fdef503a9ca82ab754d4f) 和 [构建脚本](https://github.com/shinchiro/mpv-winbuild-cmake/tree/20261210)（不使用 x86_64-v3 变体）。具体版本、对应上游提交及二进制 SHA-256 由 `deps.lock.json` 与包内 `manifest.json` 记录；版权和许可原文对应同一 mpv 上游提交。

## mpv 统计与呈现反馈

`assets/player-styles/mpv/scripts/stats.lua` 在运行时加载所选播放器内置的统计页。可选的 Windows 计时适配参考 mpv/MPlayer/mplayer2 作者和贡献者维护的 [mpv 源码](https://github.com/mpv-player/mpv/tree/afd386480c27e8556e9fdef503a9ca82ab754d4f) 中的帧记录、Lua 上下文与 D3D11 输出布局，以及 Microsoft DXGI 的帧统计接口。适配脚本没有复制 mpv 内置统计页源码。上游声明及 GPL、LGPL 原文见 `licenses/mpv-Copyright.txt`、`licenses/mpv-LICENSE.GPL.txt` 与 `licenses/mpv-LICENSE.LGPL.txt`。

## 直播协议资料

[PureLive](https://github.com/wzgrx/PureLive/tree/9406589397c9a2983f0582b0cfcb4a293f252fdb)（wzgrx 与项目贡献者，AGPL-3.0）作为 B 站游客 HLS 清单和抖音公开直播分区的协议查证来源。聚播在 `src/App/livehub-bili-guest.cs`、`src/App/livehub-lookup-douyin.cs` 中独立处理平台响应。未移植或分发该项目代码、资源或其依赖。平台内容归各自权利人所有。
