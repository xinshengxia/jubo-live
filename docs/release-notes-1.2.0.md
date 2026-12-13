# 看直播 C# 1.2.0

## 醒目留言点击修复

- 播放时点击 SC 卡片正文可以切换显示形态。点击右上角的 × 只关闭对应留言，多条卡片可以逐条关闭。
- 点击区域随卡片裁剪、折叠和播放器位置更新。卡片之间的空隙继续交给播放器处理。

Windows x64 完整版自带 mpv，精简版使用已有播放器。使用应用内离线更新时，选择本页对应的 ZIP 和 `channel.json`。

使用外部播放器时，推荐 shinchiro 最新成功构建的普通 Windows x64 版。打开[作者的构建列表](https://github.com/shinchiro/mpv-winbuild-cmake/actions/workflows/mpv_clang.yml)，选择最近一次普通 x64 作业成功的运行，登录 GitHub 后在 Artifacts 下载 `mpv-x86_64`。[11 月 25 日已核验的构建](https://github.com/shinchiro/mpv-winbuild-cmake/actions/runs/45514553107)对应上游提交 `d32c910be6`，含 Windows 全屏切换修正。

[发布页与附件](https://github.com/xinshengxia/jubo-live/releases/tag/v1.2.0)
