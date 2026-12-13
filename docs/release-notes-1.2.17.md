# 看直播 C# 1.2.17

## PotPlayer 播放与更新清理

- 全屏、还原和切换窗口时，PotPlayer 使用与 mpv 相同的透明弹幕层，减少屏幕上只剩弹幕的情况。
- B 站播放优先显示主播名和直播间标题。平台未提供完整信息时，保留已取得的内容。
- 首次创建 Fluent Glass 外观时默认收起播放列表。既有播放器设置保持不变。
- 应用内升级确认新版启动成功后，保留当前版和上一次安装的可回退版本。只清理本应用确认归属的更早程序文件。检查更新、下载和安装失败都不会触发清理。个人设置、登录信息、收藏和历史记录保留。
- [查看历次发布记录](https://github.com/xinshengxia/jubo-live/blob/master/docs/releases.md)

## 第一次看直播

初次使用推荐 win-x64-full.zip，自带 mpv。已有播放器可下载 win-x64-lite.zip。解压后运行看直播.exe。

- 缺少 mpv 时，从播放提示里下载并校验播放器。完成后继续打开原房间。下载约 83 MB，需要连接 GitHub，也可手动选择程序。
- 下载时可以查看进度或取消。网络、超时和校验错误会给出不同提示。
- 缓存损坏后，在“播放器与画质”重新下载即可。程序会另建目录恢复，保留原文件。

## 功能演示与性能记录

[9 秒界面演示](https://github.com/xinshengxia/jubo-live/blob/v1.2.17/docs/tour.md) 展示收藏、最近播放和弹幕设置，主播与房间均为合成示例。

[中转性能记录](https://github.com/xinshengxia/jubo-live/blob/v1.2.17/bench/README.md) 包含连续输入与断流恢复两种场景、三组原始样本及复测脚本。测试只计内存中的 FLV 标签读取与时间戳校正，不含网络和解码。

[发布页与附件](https://github.com/xinshengxia/jubo-live/releases/tag/v1.2.17)
