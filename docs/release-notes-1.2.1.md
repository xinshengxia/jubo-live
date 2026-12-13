# 看直播 C# 1.2.1

## 弹幕窗口的全屏切换

播放器进入全屏、调整尺寸或恢复窗口时，C# 版会先按新尺寸提交带逐像素透明度的弹幕画面，再显示覆盖窗口。如果 Windows 拒绝提交，应用会隐藏旧画面并重试；恢复后会继续显示弹幕和醒目留言。

已在 Windows 上验证 mpv 全屏往返、弹幕窗口提交失败后的恢复、醒目留言点击和空白区域的鼠标穿透。

Windows x64 完整包附带 shinchiro 的 11 月 25 日普通 x64 构建，精简包使用已有播放器。单独下载 mpv 可查看[当前推荐](https://github.com/xinshengxia/jubo-live#recommended-mpv)。

已安装的用户可从主界面左下角检查更新。离线更新时选择对应的 ZIP 和本页的 `channel.json`。

[发布页与附件](https://github.com/xinshengxia/jubo-live/releases/tag/v1.2.1)
