# 看直播 C# 1.1.11

## C# 1.1.11

- 改善滚动弹幕的绘制节奏，减少整窗复制。播放时按 Ctrl+Alt+↑ 或 ↓ 可微调字号。
- mpv 和 PotPlayer 可分别保存播放外观。mpv 可选 ModernZ 控制栏和缩略图，PotPlayer 可选 Fluent Glass。
- B站优先使用平台接口取流，支持可选 FLV 中转和 yt-dlp 回退。收藏和最近播放可查看房态查询进度及失败原因。
- 「账号与登录」可用当前 Windows 用户的 DPAPI 加密已保存的平台凭据。启用后，切回 1.1.10 或更早版本前，请先在新版点「还原旧版格式」。换电脑或 Windows 用户时需重新登录。

**Windows x64 下载**：full 自带 mpv，lite 可选择本机已有的 mpv 或 PotPlayer。两个包各附 SHA-256 校验文件。升级前保留原有 data、runtime 和个人配置。

[发布页与附件](https://github.com/xinshengxia/jubo-live/releases/tag/v1.1.11)
