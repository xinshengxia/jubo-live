# 从收藏打开一场直播

[返回首页](../README.md) · [下载 C# 版](https://github.com/xinshengxia/jubo-live/releases/latest)

下面是 C# 版的原生界面逐页演示。每个画面停留 3 秒，使用虚构房间和模拟状态，不连接直播平台。

![在收藏页选房间，查看最近播放，再打开弹幕设置](showcase/tour.png)

| 时间 | 操作 | 要看哪里 |
| --- | --- | --- |
| 0–3 秒 | 在「我的收藏」选中一张卡片 | 金色边框标出当前选择。卡片下方的两个按钮可分别启动 mpv 和 PotPlayer。 |
| 3–6 秒 | 切到「最近播放」 | 顶端切换平台。每一行列出房间和上次播放时间，右侧可重新打开。 |
| 6–9 秒 | 打开「弹幕与 SC 设置」 | 在「显示与内容」中设置弹幕速度、透明度和显示区域。调整完点右下角保存。 |

## 没有播放器时

第一次用，推荐 **win-x64-full.zip**，自带 mpv。已有播放器可选 **win-x64-lite.zip**。完整解压，运行 `看直播.exe`。

轻量版提示下载时，选 **是** 获取 mpv，选 **否** 指定已有程序或快捷方式。完整版一般会直接开始播放。下载期间可取消。完成校验和保存后，应用会继续打开原房间。若更换了房间，请重新点击播放。

在主界面左下角点 **更新 mpv**，首次使用也能一键安装。应用从 [shinchiro 正式发布页](https://github.com/shinchiro/mpv-winbuild-cmake/releases/latest) 获取普通 Windows x64 构建（约 35 MB），核对大小和 SHA-256，检测 OpenAL 后切换播放器。取消或失败时保留原设置。

推荐 [20261210](https://github.com/shinchiro/mpv-winbuild-cmake/releases/tag/20261210) 或后续正式版。GitHub 接口限流时使用内置的 20261210 信息。可在「播放器与画质」手动选回已有的 mpv.exe。
