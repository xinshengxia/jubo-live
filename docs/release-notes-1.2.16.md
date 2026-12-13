# 看直播 C# 1.2.16

此版取代已撤回的 1.2.15，已安装该版的用户可直接检查更新。

## 收藏卡片与醒目留言

- 修正收藏卡片左上角和右上角的锯齿与暗边。头像改用 96 像素缓存，改善高缩放下的清晰度。
- 完整 SC 卡片的标题和正文使用统一圆角轮廓，避免交界处缺角、重叠和透底。
- 程序包仅附本版更新说明。[查看历次发布记录](https://github.com/xinshengxia/jubo-live/blob/master/docs/releases.md)

## 第一次看直播

初次使用推荐 win-x64-full.zip，自带 mpv。已有播放器可下载 win-x64-lite.zip。解压后运行看直播.exe。

- 缺少 mpv 时，从播放提示里下载并校验播放器。完成后继续打开原房间。下载约 83 MB，需要连接 GitHub，也可手动选择程序。
- 下载时可以查看进度或取消。网络、超时和校验错误会给出不同提示。
- 缓存损坏后，在“播放器与画质”重新下载即可。程序会另建目录恢复，保留原文件。

## 功能演示与性能记录

[9 秒界面演示](https://github.com/xinshengxia/jubo-live/blob/v1.2.16/docs/tour.md) 展示收藏、最近播放和弹幕设置，主播与房间均为合成示例。

[中转性能记录](https://github.com/xinshengxia/jubo-live/blob/v1.2.16/bench/README.md) 包含连续输入与断流恢复两种场景、三组原始样本及复测脚本。测试只计内存中的 FLV 标签读取与时间戳校正，不含网络和解码。

[发布页与附件](https://github.com/xinshengxia/jubo-live/releases/tag/v1.2.16)
