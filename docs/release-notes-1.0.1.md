# 看直播 C# 1.0.1

# jubo-live 1.0.1

Windows 绿色版四平台直播启动器：B站 / 虎牙 / 斗鱼 / 抖音，支持 mpv、用户自备的 PotPlayer、弹幕覆盖层、主播搜索、收藏与最近播放。

## 下载

| 文件 | 用法 |
| --- | --- |
| `jubo-live-1.0.1-win-x64-full.zip` | 自带 mpv，解压后双击 `看直播.exe` |
| `jubo-live-1.0.1-win-x64-lite.zip` | 不带播放器，首次使用在“播放器路径”指定自己的 mpv 或 PotPlayer |

系统要求：Windows 10/11 64 位。PotPlayer 不随包分发。

## 更新

- 继续清理发布包中的非公开构建信息，并在发布前增加隐私检查。
- 修复主窗口底部按钮显示不全。
- 程序内置自己的图标。
- 改进 B 站 mpv 标题中的帧率、编码和码率显示。

发布包不含账号 Cookie、API Key、浏览器登录目录、个人收藏或观看历史，也不携带本机日志。登录和个人设置由用户在本机配置；AI 搜索需使用自己的 DeepSeek Key。

## 验证与校验

两个发布包分别通过 153 项离线回归（14,986 条断言）、隐藏控件布局检查、依赖与包内文件哈希校验及隐私扫描。本次发布未重新进行四平台在线播放或实际多屏 DPI 验收。

```text
2c003e4bab07d35745489415117e66e7e9509a47678346fc1a5ed2d807b2253b  jubo-live-1.0.1-win-x64-full.zip
d0e2475f0cd2caf649ae64577bb7a894254fb5217816a72a8824eb135980c05d  jubo-live-1.0.1-win-x64-lite.zip
```

对应源码与程序 build ID 使用同一公开提交。第三方许可及来源见包内 `THIRD_PARTY_NOTICES.md`、`LICENSE` 与 `licenses/`。

## full 包 mpv 运行时修订

full 包现使用普通 x86_64 构建的 mpv `v0.41.0-1186-ga2cd83c56`（不使用 x86_64-v3 变体）。替换后的归档通过 H.264 软件/D3D11 硬件解码、启动器自检、文件哈希、许可及隐私检查。启动器字节及原 build ID 保留；当次 lite ZIP 与校验文件未变。

本次仅更新 full 的播放器及相应元数据；启动器原离线回归记录保留。打包修订见 [v1.0.1 标签](https://github.com/xinshengxia/jubo-live/tree/v1.0.1)。

> 2026-10-19：本页两个 ZIP 与同名校验文件已重新生成，仅用于移除包内元数据中的非公开构建来源注释；程序二进制、build ID、功能与许可均未改变。

[发布页与附件](https://github.com/xinshengxia/jubo-live/releases/tag/v1.0.1)
