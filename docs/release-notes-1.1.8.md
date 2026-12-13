# 看直播 C# 1.1.8

# jubo Live 1.1.8

修复 mpv 长时间播放音画不同步（声音持续提前）。

- mpv 默认改用 **OpenAL Soft → WASAPI** 音频输出，绕开 mpv 直连 WASAPI 在部分设备驱动上的设备延迟误报（本机现场：约 12 毫秒的待播放队列被报告成约 5.59 秒）。随包提供最小 OpenAL 配置，仅作用于本程序拉起的 mpv 子进程；不写系统环境变量、不改全局 mpv 配置。
- 启动前会用无窗口 `--ao=help` 检查所选 mpv 是否支持 OpenAL；不支持时给出明确错误，不会静默无声播放。full 包自带的 mpv 已支持。
- 保持原有 `video-sync=audio` / `framedrop=vo` / `autosync=30` 策略，新增音频输出初始化失败即停止的保护。
- **PotPlayer 路径不变**：PotPlayer 不经过 mpv 的音频后端，本版不改动其设置与启动参数；其同步仍由 PotPlayer 自身渲染器/设置决定。

## 验证

- 本机离线加固回归（Headless）：**231 passed / 0 failed / 12 skipped（243 用例），5919 条断言**；构建、自检、凭据与发布资产检查通过。
- 修复依据的真实直播验证：当前会话切换 OpenAL 后用户确认同步/音质正常；随后连续两小时实播复测（7198 个样本）未复现累计漂移，音频输出警告、缓冲暂停、解码丢帧均为 0。

## 附件

- `jubo-live-1.1.8-win-x64-full.zip`：自带 mpv（推荐）
- `jubo-live-1.1.8-win-x64-lite.zip`：不带播放器，请在「播放器与画质」页指定自己的 mpv（需带 OpenAL）或 PotPlayer
- 每个 ZIP 附同名 `.sha256` 校验文件

升级保留原有 `data`、`runtime`、收藏、历史、配置与登录态。

[发布页与附件](https://github.com/xinshengxia/jubo-live/releases/tag/v1.1.8)
