# 模块地图与耦合热点（现状 · 2026-12-11）

> 用途：动手前先看这张表，估出"改这一处会波及谁"。数字是当前真实规模。

## 1. 项目构成

| 项目 | 类型 | 代码量 | 职责 |
| --- | --- | --- | --- |
| `LanRemote.Shared` | 类库 | ≈ 60 KB | 协议、消息、发现、日志、纯策略 |
| `LanRemote.Agent` | 类库 + 兼容 exe（Shim） | ≈ 330 KB | 被控端全能力：抓屏/编码/输入注入/文件/电源/自更新。入口 `AgentEntry.Run(args)`，被单 exe 与被控 exe 共用 |
| `LanRemote.Client` | WPF 应用（产物名 `LanRemote.exe`） | ≈ 330 KB | **唯一产品入口**：`--role=controller` 起主控台，`--role=controlled` 转调 `AgentEntry` |
| `LanRemote.Tests` | 控制台 | 新增 | 纯策略单测（无 NuGet 依赖） |

## 2. 现状依赖图

```
LanRemote.Shared ──┬── Protocol.cs / Messages.cs / Features.cs / Discovery.cs / Log.cs
                   └── Video/QualityLadder.cs      （本轮新增）
                   └── Roles/PeerRole.cs, RoleProfile.cs （本轮新增）

LanRemote.Agent  ──► Shared
  Program.cs ──► AgentOptions ──► AgentServer ──► AgentSession ★（71KB，中枢）
                                   ├─► Capture/ScreenCapture, DxgiOutputs
                                   ├─► Encoding/H264Encoder, RawDiffEncoder
                                   ├─► Input/InputInjector, InputDispatcher, GamepadInjector, Hid/*
                                   ├─► Desktop/SecureDesktop, SecureInputAgent
                                   ├─► Net/FileServe
                                   ├─► SystemTools/{Power,Audio,DisplayMode,PrivacyMask}
                                   ├─► Discovery/BeaconService
                                   └─► Service/{AgentService, ServiceInstaller}

LanRemote.Client(=LanRemote.exe) ──► Shared
                              └──► Agent（仅在 --role=controlled 时转调入口）
  Program.cs ──► MainWindow ★（175KB / ≈4400 行，上帝对象）
                   ├─► Ui/MainLayout（界面构建）
                   ├─► ClientSession（协议客户端）
                   ├─► VideoPipeline ──► Decoding/H264Decoder（ffmpeg 子进程）
                   ├─► Net/{FileClient, DiscoveryListener, DeviceStore}
                   ├─► Input/GamepadPoller
                   └─► ControlCenter
```

★ = 中枢文件，改动风险最高。

## 3. 耦合热点（按危险程度排序）

| # | 热点 | 现状 | 为什么危险 | 处置 |
| --- | --- | --- | --- | --- |
| H1 | `MainWindow.cs` 4400 行 | 连接、解码、呈现、输入、文件、画质自适应、剪贴板、UI 全在一个类 | 任何一处改动都要重新理解全文；改视频容易碰坏输入 | 按"纯策略 → 服务 → UI"三段往外搬，**一次只搬一块并跑 3 轮基准** |
| H2 | `AgentSession.cs` 71KB | 采样、编码、发送、输入、心跳、自愈全在一个类 | 同 H1 的被控端版本 | P2 阶段按能力拆接口后再拆类 |
| H3 | Client ↔ Agent 能力不共享 | 解码只在 Client，编码只在 Agent | 无法角色互调（同一台机器不能既被控又主控） | 见 SPEC §5 迁移路线 |
| H4 | 解码器参数强耦合 | `hwaccel / hwdownload 格式 / 滤波 / pix_fmt` 必须成套 | 错一个就黑屏且进程不退，日志还只是 warning | 参数集中在 `H264Decoder.StartCore` 一处生成 + 启动期校验 |
| H5 | 渲染通道与缓冲所有权 | 帧缓冲由解码线程生产、UI 线程消费、`ArrayPool` 归还 | 漏归还即 11MB/帧泄漏（本轮已修） | 契约写死：**谁 Rent 谁 Return，消费方负责归还** |
| H6 | 自适应策略散落 | 阈值在 `AdaptiveTick`，档位在 `FpsLadder`，真彩看门狗另算 | 三处各自为政，出现"设 60 得 30" | 档位已抽成 `QualityLadder`；阈值仍待抽 |

## 4. 影响面速查

改这些位置时，**必须重跑**对应验证：

| 改动位置 | 最小验证 | 建议回归 |
| --- | --- | --- |
| `Shared/Protocol.cs`、`Messages.cs` | 两端连一次，握手成功 | 真彩开/关各一轮 |
| `Shared/Video/QualityLadder.cs` | `LanRemote.Tests` | 一轮 60s 基准，确认不掉档 |
| `Decoding/H264Decoder.cs` | 真彩 + 非真彩各一轮 | 3 轮连击 |
| `MainWindow.RenderPending / OnFrame` | 看「写图 / 显示 / GC2」 | 3 轮连击 + 界面巡检 |
| `MainWindow.ResolveVideoSize` | 看「渲染 WxH」与显示帧率 | 2560 与 1280 各一轮 |
| `AgentSession` / `H264Encoder` | 被控端心跳出帧数 | 3 轮连击 |
| `Ui/MainLayout.cs` | 手动点一遍面板 | 界面巡检 |

## 5. 目标模块边界（迁移完成后应长这样）

```
LanRemote.Shared
  Protocol/  Messages/  Discovery/  Log/
  Video/     QualityLadder, RenderSizePolicy
  Roles/     PeerRole, RoleProfile, RoleCapabilities

LanRemote.Core
  Capture/   IScreenCapture, DxgiCapture, GdiCapture
  Encode/    IVideoEncoder, NvencEncoder, SoftwareEncoder
  Decode/    IVideoDecoder, FfmpegDecoder
  Present/   IFramePresenter, WriteableBitmapPresenter
  Input/     IInputSource, IInputSink
  Session/   RemoteSession（协议+加密+心跳+时钟对齐）
  Roles/     ControlledRole, ControllerRole（装配）

LanRemote.Shell  ← 唯一宿主，--role 切换
```

**判定"拆对了"的标准**：新增一个解码器实现，不改 `MainWindow`；
新增一个角色，不改 `Session`；改渲染参数，不碰协议。
