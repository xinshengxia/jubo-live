# src/Brotli —— B站弹幕 protover=3 解码用 brotli 解码子集

本目录是第三方代码（vendored）与一层本地封层，只用于 `BiliDanmakuClient` 解码 B站弹幕
WebSocket 的 `op=5, ver=3` 帧（帧体是原始 brotli 流，解出的字节是同一套嵌套帧）。
正常路径仍请求 `protover=2`（zlib）；ver=3 是防御性兼容分支。

## 上游与许可

- 项目：[master131/BrotliSharpLib](https://github.com/master131/BrotliSharpLib)（MIT，Copyright (c) 2017 master131）
- 固定 commit：`f0f587c8d7c96a48df04ce1bb80ff77232061e0d`
- 本地只取“解码”子集；来源/许可原文与哈希见 `THIRD_PARTY_NOTICES.md`、`licenses/SOURCES.json`，
  原文在 `licenses/BrotliSharpLib-LICENSE.txt` 与 `licenses/brotli-reference-LICENSE.txt`
  （后者是上游随带的 Google Brotli 参考实现 MIT 原文 `Brotli-LICENSE`）。

## 文件映射（上游路径 → 本地文件）

[构建脚本](../../Build-Hardened.ps1) 使用稳定版 .NET SDK 编译 [live-hub.csproj](../../live-hub.csproj)。
项目按 `src\*\*.cs` 收集源码。上游解码子目录在此处合并，两个重名文件按下表改名。

| 上游路径 | 本地文件 | 说明 |
| --- | --- | --- |
| `Constants.cs` | `Constants.cs` | 共享常量 |
| `Structures.cs` | `Structures.cs` | 共享结构/委托 |
| `Helpers.cs` | `Helpers.cs` | **有本地补丁**（见下） |
| `Detect.cs` | `Detect.cs` | 端序/CPU 探测 |
| `Decode/BitReader.cs` | `BitReader.cs` | 解码 |
| `Decode/Constants.cs` | `DecodeConstants.cs` | 解码常量（改名，避免与共享同名） |
| `Decode/Decode.cs` | `Decode.cs` | 解码主状态机 |
| `Decode/Huffman.cs` | `Huffman.cs` | 解码 |
| `Decode/State.cs` | `State.cs` | 解码状态生命周期 |
| `Decode/Structures.cs` | `DecodeStructures.cs` | 解码结构（改名，避免与共享同名） |
| `Decode/Tables.cs` | `Tables.cs` | 静态字典/查表（约 903 KiB） |
| `Decode/Transform.cs` | `Transform.cs` | 解码 |
| `Brotli.cs`（仅 DecompressBuffer 的解压循环） | `BiliBrotli.cs` | **本地封层**：分块输出 + 展开预算；去掉压缩门面 |
| `BrotliStream.cs` / `Encode/*` / `Licensed` 根 `Tables.cs` | 未包含 | 仅编码或仅压缩使用 |

逐文件 SHA-256（上游原文与本地文件）可由本说明下方命令复算；只有 `Helpers.cs` 因本地补丁不同。

## 本地补丁与编译

1. `Helpers.cs` 顶部的 `#define NET20` 只用于选择上游自带的可移植内存复制与填充实现。应用的 Windows 目标由 [Directory.Build.props](../../Directory.Build.props) 根据所选 SDK 主版本确定。
2. `BiliBrotli.cs` 在本地封装上游解压循环，按 64 KiB 分块输出并检查 `DanmakuMessageLimits` 的展开预算。接收端仅使用解码功能。
3. 解码子集使用 `unsafe` 和 `stackalloc`。项目已设置 `<AllowUnsafeBlocks>true</AllowUnsafeBlocks>`。构建和测试使用同一套 [SDK 配置](../../docs/build.md)。

## 测试向量生成方式

测试（`tests/BiliBrotliTests.cs`）里的 brotli 压缩常量由本机 Python 生成，命令等价于：

```text
python -c "import brotli,struct,json; body=json.dumps({...},ensure_ascii=False,separators=(',',':')).encode(); inner=struct.pack('>IHHII',16+len(body),16,0,5,1)+body; open('inner.br','wb').write(brotli.compress(inner,quality=4,lgwin=22))"
```

即“先构造一个普通 ver=0 嵌套帧（16 字节大端头 + JSON），再用 brotli 压缩成 ver=3 帧体”。
运行测试不需要 Python/brotli，也不联网。

## 复核命令（只读）

```powershell
Get-ChildItem src/Brotli -Filter *.cs | Get-FileHash -Algorithm SHA256
```
