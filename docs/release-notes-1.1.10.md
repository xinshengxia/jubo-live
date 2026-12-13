# 看直播 C# 1.1.10

## C# 1.1.10

- 使用 mpv 看直播时，输入流意外结束会在原窗口重新加载。网络或线路暂时不可用时，启动器逐步延长重试间隔，恢复后继续播放。主动暂停的会话仍然保持暂停。
- 当平台明确返回下播时，启动器提示房间已下播。B站接口报错或缺少业务状态码时显示状态未知；重播与抖音网页验证保留各自提示。
- 启动器及完整包内置 mpv 现在加载同版 Lua 脚本。普通媒体的 mpv 会话保持原先的文件结束行为。

| Windows x64 下载 | 使用方法 |
| --- | --- |
| `jubo-live-1.1.10-win-x64-full.zip` | 内置 mpv，解压后运行「看直播.exe」。 |
| `jubo-live-1.1.10-win-x64-lite.zip` | 使用已有 mpv 或 PotPlayer，在「播放器与画质」选择路径。 |

两个包各附同名 `.sha256` 校验文件，包内 `manifest.json` 列出文件校验值及构建提交。升级时退出启动器，保留原有 `data`、`runtime`、配置和已经设置的工具路径。B站仍使用单独配置的 yt-dlp，初次设置见包内使用说明及[官方固定版本下载页](https://github.com/yt-dlp/yt-dlp/releases/tag/2026.08.19)。

[发布页与附件](https://github.com/xinshengxia/jubo-live/releases/tag/v1.1.10)
