# 看直播 C# 1.0.2

# jubo-live 1.0.2

Windows 10/11 64 位绿色版，支持 B站、虎牙、斗鱼、抖音、弹幕、主播查询、收藏与最近播放。

## 下载

| 文件 | 说明 |
| --- | --- |
| jubo-live-1.0.2-win-x64-full.zip | 自带普通 x86_64 mpv，解压运行看直播.exe |
| jubo-live-1.0.2-win-x64-lite.zip | 自备 mpv 或 PotPlayer，首次使用选择播放器路径 |

每个 ZIP 附同名 .zip.sha256。附件直接显示规范文件名，标签为空。PotPlayer 不随包分发。

## 修复

- 修复快速连续新增收藏时，毫秒时间戳备份文件可能重名而中断保存的问题；每次备份使用独立名称。
- 自用更新先隔离构建验收，再备份并覆盖受控程序文件，保留 Cookie、登录目录、收藏、历史和个人配置；失败时回退。
- 发布从干净源码和哈希锁定依赖生成全新 staging；增强最终 ZIP、组件目录树、许可和隐私检查。
- 版本统一由 VERSION 文件控制；构建和测试有超时，CI 日志明确列出无桌面模式的未验证项。

full 使用 mpv v0.41.0-1186-ga2cd83c56 普通 x86_64 构建，与已验证的 1.0.1 full 播放器一致。

## 验证与来源

full/lite 各通过 154 项完整本机离线回归（15,058 条断言，失败 0、跳过 0）、隐藏控件检查、依赖及全部包内文件哈希、许可与隐私验收，并对最终 ZIP 解压后重新自检。

GitHub 托管 CI 的 legacy/SDK 两条路径各 144 通过、0 失败、10 跳过：9 项原生桌面布局/DPI 检查未在无桌面模式执行，另 1 项缺少系统 WIC WebP 能力；本机完整验收均执行通过。未重新进行四平台真实在线播放或实机多屏拖拽验收。

程序 build ID 保持 1.0.2+eafd7f9fdfb3（原构建时间 2026-10-16T20:39:28Z）；源码见 [v1.0.2 标签](https://github.com/xinshengxia/jubo-live/tree/v1.0.2)。1.0.1 历史保留。

发布包没有账号 Cookie、API Key、浏览器登录目录、个人收藏、观看历史或本机日志；使用后产生的数据只留在本机。许可原文与来源见包内 LICENSE、THIRD_PARTY_NOTICES.md 和 licenses/。

```text
3b71b1c9cbeb12ea42178468e25ab05a6bddf12a34aac75e69d40353c4e56dea  jubo-live-1.0.2-win-x64-full.zip
ced7fcc322dbba393add802e372b94e77ad1cd84a545173eaa979c791703f7f4  jubo-live-1.0.2-win-x64-lite.zip
```

> 2026-10-19：本页两个 ZIP 与同名校验文件已重新生成，仅用于移除包内元数据中的非公开构建来源注释；程序二进制、build ID、功能与许可均未改变。

[发布页与附件](https://github.com/xinshengxia/jubo-live/releases/tag/v1.0.2)
