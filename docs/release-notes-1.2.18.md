# 看直播 C# 1.2.18

## 一键更新 mpv

在主界面左下角点 **更新 mpv**，首次使用也能一键安装。应用从 [shinchiro 正式发布页](https://github.com/shinchiro/mpv-winbuild-cmake/releases/latest) 获取普通 Windows x64 构建（约 35 MB），核对大小和 SHA-256，检测 OpenAL 后切换播放器。取消或失败时保留原设置。

推荐 [20261210](https://github.com/shinchiro/mpv-winbuild-cmake/releases/tag/20261210) 或后续正式版。GitHub 接口限流时使用内置的 20261210 信息。可在「播放器与画质」手动选回已有的 mpv.exe。

完整版内置同一份 shinchiro 20261210 普通 x64 播放器。保留中转解析失败时只记录异常类型的修复。

## 命令行更新

在程序目录中运行 `看直播.exe --check-update` 检查聚播版本，运行 `看直播.exe --update` 更新聚播，运行 `看直播.exe --update-mpv` 只安装或更新 mpv。

聚播更新沿用签名通告和原安装类型。请先退出其他实例。命令返回 0 表示无需更新或已校验安装包并交给安装器，安装器随后替换程序、重启并检查启动结果。可重定向标准输出查看版本和交接记录。mpv 更新等到检测和路径保存完成才返回 0。

- [查看历次发布记录](https://github.com/xinshengxia/jubo-live/blob/master/docs/releases.md)

## 第一次看直播

初次使用推荐 win-x64-full.zip，自带 mpv。已有播放器可下载 win-x64-lite.zip。解压后运行看直播.exe。

- 缺少 mpv 时，从播放提示里下载并校验播放器。完成后继续打开原房间。下载约 35 MB，需要连接 GitHub，也可手动选择程序。
- 下载时可以查看进度或取消。网络、超时和校验错误会给出不同提示。
- 缓存损坏后，在“播放器与画质”重新下载即可。程序会另建目录恢复，保留原文件。

## 功能演示与性能记录

[9 秒界面演示](https://github.com/xinshengxia/jubo-live/blob/v1.2.18/docs/tour.md) 展示收藏、最近播放和弹幕设置，主播与房间均为合成示例。

[中转性能记录](https://github.com/xinshengxia/jubo-live/blob/v1.2.18/bench/README.md) 包含连续输入与断流恢复两种场景、三组原始样本及复测脚本。测试只计内存中的 FLV 标签读取与时间戳校正，不含网络和解码。

[发布页与附件](https://github.com/xinshengxia/jubo-live/releases/tag/v1.2.18)
