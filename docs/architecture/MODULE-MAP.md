# 模块地图与耦合热点（现状 · 2026-12-11）

> 用途：动手前先看这张表，估出"改这一处会波及谁"。数字是当前真实规模。

## 1. 项目构成

| 项目 | 类型 | 代码量 | 职责 |
| --- | --- | --- | --- |
| `LanRemote.Shared` | 类库 | ≈ 60 KB | 协议、消息、发现、日志、纯策略 |
| `LanRemote.Host` | WPF 薄壳 exe（产物名 `LanRemote.exe`） | 很小 | 唯一入口：解析 `--role` 后装配 `Client` 或 `Agent`；两个能力层互不引用 |
| `LanRemote.Client` | WPF 类库 | ≈ 330 KB | 控制端界面与协议客户端；Token 落盘走 DPAPI |
| `LanRemote.Agent` | 类库 + 兼容 exe（Shim） | ≈ 330 KB | 被控端全能力：抓屏/编码/输入注入/文件/电源/自更新。入口 `AgentEntry.Run(args)`，被单 exe 与被控 exe 共用 |
| `LanRemote.Tests` | 控制台 | 新增 | 纯策略单测（`tools/UnitTests`）+ 架构护栏（`tools/ArchTests`，无 NuGet 依赖） |

## 2. 现状依赖图

```
LanRemote.Shared ──┬── Protocol.cs / Messages.cs / Features.cs / Discovery.cs / Log.cs
                   └── Video/QualityLadder.cs      （本轮新增）
                   └── Roles/PeerRole.cs, RoleProfile.cs, CapabilityPolicy.cs（能力闸门）, AuthRateLimiter.cs（错码限流）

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

LanRemote.Client（WPF 类库）──► Shared
  MainWindow.cs ★（连接/渲染/文件/画质 + 8 个 partial 模块）
                   ├─► Ui/MainLayout（界面构建）
                   ├─► ClientSession（协议客户端）
                   ├─► VideoPipeline ──► Decoding/H264Decoder（ffmpeg 子进程）
                   ├─► Net/{FileClient, DiscoveryListener, DeviceStore, ProtectedToken(DPAPI)}
                   ├─► Input/GamepadPoller
                   └─► ControlCenter

LanRemote.Host（薄壳 exe，产物 LanRemote.exe）──► Client + Agent + Shared
  Program.cs ──► 按 --role 调 MainWindow 或 AgentEntry.Run(args)
```

★ = 中枢文件，改动风险最高。

## 3. 耦合热点（按危险程度排序）

| # | 热点 | 现状 | 为什么危险 | 处置 |
| --- | --- | --- | --- | --- |
| H1 | `MainWindow.cs` 3409 行（已拆 8 个 partial） | 连接、渲染、文件、画质自适应等仍在主文件 | 拆分前 6071 行；机械拆出后行数棘轮 ≤3409，但跨模块字段仍集中在主文件 | 继续按"服务/渲染"往外搬，每步构建 + 单测 + 界面巡检 |
| H2 | `AgentSession.cs` 3549 行（已拆 4 个 partial） | 主流程、管线、接收、控制消息仍在一个类 | 拆分前 3969 行；诊断/输入看门狗/剪贴板/退出兜底已独立 | 继续按握手/管线/输入收包分模块，每搬一块单独回归 |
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
