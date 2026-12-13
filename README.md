# 看直播 · C# 版

在 Windows 10/11 x64 上用 mpv 或 PotPlayer 看 **B站、虎牙、斗鱼、抖音**。收藏不同平台的主播，在播放窗口看弹幕和醒目留言，断流时尝试自动重连。

[下载最新版](https://github.com/xinshengxia/jubo-live/releases/latest) · [使用说明](使用说明.md) · [反馈问题](https://github.com/xinshengxia/jubo-live/issues)

## 第一次用，选哪个？

| 下载包 | 适合谁 |
| --- | --- |
| **win-x64-full.zip** | 推荐首次使用。自带 mpv，解压就能看 |
| **win-x64-lite.zip** | 已有播放器，或希望首次播放时再下载 mpv |

1. 完整解压到可写目录，双击 **看直播.exe**。
2. 粘贴直播间链接，按回车用 mpv 播放。使用 PotPlayer 时选择对应的播放按钮。
3. 轻量版找不到 mpv 时，选“是”下载并校验，选“否”指定已有程序或快捷方式。完成后继续播放原房间。

<a id="recommended-mpv"></a>

### 播放器和数据

- 在“播放器与画质”中也能下载 mpv。下载约 83 MB，需要访问 GitHub。网络受限时建议直接使用完整版。
- 收藏、历史与账号数据请妥善保管，升级前备份 data 目录。不要在反馈中附带凭据或签名链接。
- 左下角可检查更新。也推荐体验 [Rust 版](https://github.com/xinshengxia/jubo-live-rust)，两版数据独立，收藏可手动导出和导入。

## 常用功能

搜索主播、分平台收藏、最近播放、画质与延迟调节、弹幕过滤、播放器外观和观看会话。详见[使用说明](使用说明.md)。

[构建与验证](docs/build.md) · [离线检查](https://github.com/xinshengxia/jubo-live/actions) · [第三方许可](THIRD_PARTY_NOTICES.md)
## 许可与声明

- 随包分发的 mpv 采用 GPL/LGPL，许可原文见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) 与 `licenses/`。
- **PotPlayer 不随包分发**：它是专有免费软件，其许可不允许再分发；本程序支持调用它，但需要用户自备并在界面里指定路径。
- 本程序只做「本地播放器 + 平台公开页面/接口」的搬运：不破解、不下载、不转播、不提供任何内容源。直播内容版权归各平台与主播所有，请遵守各平台服务条款，仅供个人学习与自用。
- 本项目采用 **GPL-3.0**（见 [LICENSE](LICENSE)）：可以自由使用、修改、再分发，但**再分发衍生作品时必须同样以 GPL-3.0 授权，并提供对应源码**。第三方组件（mpv、yt-dlp 等）各自保留其原始许可，见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) 与 `licenses/`。
