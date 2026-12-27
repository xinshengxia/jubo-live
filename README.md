<div align="center">

# 看直播 · C# 版

**跨平台收藏主播，用 mpv 或 PotPlayer 看直播和弹幕。**

B站　·　虎牙　·　斗鱼　·　抖音

[**下载 Windows x64 版**](https://github.com/xinshengxia/jubo-live/releases/latest)　 · 　[9 秒看操作](docs/tour.md)　 · 　[使用指南](使用说明.md)　 · 　[反馈问题](https://github.com/xinshengxia/jubo-live/issues)

</div>

<picture>
  <source media="(prefers-color-scheme: light)" srcset="docs/showcase/light.png">
  <img src="docs/showcase/dark.png" width="100%" alt="收藏工作台，左侧按开播状态展示主播，右侧可从最近播放返回房间">
</picture>

<sub>应用实际界面。主播、房间、状态和历史均为演示数据。 [深色大图](docs/showcase/dark.png) · [浅色大图](docs/showcase/light.png)</sub>

## 第一次看直播

1. 第一次用，推荐 **win-x64-full.zip**，自带 mpv。已有播放器可选 **win-x64-lite.zip**。完整解压，运行 `看直播.exe`。
2. 在 **我的收藏** 粘贴直播间链接，按回车用首选播放器打开，默认是 mpv。按 **Shift+回车** 可指定 PotPlayer。
3. 轻量版提示下载时，选 **是** 获取 mpv，选 **否** 指定已有程序或快捷方式。完整版一般会直接开始播放。

在主界面左下角点 **更新 mpv**，首次使用也能一键安装。应用从 [shinchiro 正式发布页](https://github.com/shinchiro/mpv-winbuild-cmake/releases/latest) 获取普通 Windows x64 构建（约 35 MB），核对大小和 SHA-256，检测 OpenAL 后切换播放器。取消或失败时保留原设置。

推荐 [20261210](https://github.com/shinchiro/mpv-winbuild-cmake/releases/tag/20261210) 或后续正式版。GitHub 接口限流时使用内置的 20261210 信息。可在「播放器与画质」手动选回已有的 mpv.exe。

遇到平台验证提示时再登录。PotPlayer 需要自备。

## 命令行更新

从 **1.2.18** 起，在解压后的程序目录打开 PowerShell，按需执行下面任意一条。更新聚播前，请先退出其他实例。

```powershell
# 只检查聚播版本，显示 current 和 latest
.\看直播.exe --check-update | Out-Host

# 更新聚播，沿用当前安装类型并在安装后重启
.\看直播.exe --update | Out-Host

# 只安装或更新 mpv，与主界面「更新 mpv」按钮相同
.\看直播.exe --update-mpv | Out-Host
```

运行后输入 `$LASTEXITCODE` 查看结果。非零表示命令失败。返回 0 时，按所用命令判断进度。

- **聚播**　`current` 是当前版本，`latest` 是签名通告中的版本。发现新版时，`--update` 校验安装包后退出，由安装器继续替换和重启。可查看输出中的状态文件，或在重启后再次检查版本。
- **mpv**　显示 `mpv=` 开头的路径，表示 OpenAL 检测通过，应用已保存播放器路径。两版聚播可以共用下载文件，各自保存选择。

## 三个常用操作

| 想做什么 | 在哪里操作 |
| --- | --- |
| 开播就看 | 在收藏卡片上选 mpv 或 PotPlayer。选中房间后按 `Enter` 用 mpv，按 `Shift + Enter` 用 PotPlayer。 |
| 找回上次的直播间 | 点 **最近播放**，切换平台，从记录右侧选择播放器。 |
| 看清画面又保留弹幕 | 在 **弹幕与 SC 设置** 调小字号、限制显示区域或合并重复弹幕，调整后记得保存。 |

<details>
<summary>展开界面演示 · 收藏 → 最近播放 → 弹幕设置</summary>

![每三秒切换一个实际界面的操作演示](docs/showcase/tour.png)

[逐步查看操作说明](docs/tour.md)

</details>

## 播放器与数据

- 已有播放器可以沿用原来的设置。[播放器设置](使用说明.md) · [Rust 版下载](https://github.com/xinshengxia/jubo-live-rust/releases/latest)
- 收藏和历史保存在本机。两个版本的数据独立，换版本前请备份并主动导出收藏。
- 只从本仓库发布页下载。反馈时请附版本、平台和错误提示，勿附登录凭据、个人数据或带签名的直播地址。

[当前版本说明](https://github.com/xinshengxia/jubo-live/releases/latest) · [历次发布说明](https://github.com/xinshengxia/jubo-live/blob/master/docs/releases.md)

## 开发与验证

[性能基准和原始样本](bench/README.md) · [自动化检查](https://github.com/xinshengxia/jubo-live/actions) · [许可证](LICENSE) · [第三方声明](THIRD_PARTY_NOTICES.md)

[构建说明](docs/build.md) · [更新清单](docs/更新清单发布.md) · [了解 Rust 版](https://github.com/xinshengxia/jubo-live-rust)

C# 版以 GPL-3.0 发布。请保留第三方许可和署名，分发衍生作品时提供对应源码。
