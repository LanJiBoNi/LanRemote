# 查阅入口（INDEX）

> **只读这一页就能开始干活。** 所有规格以 `SPEC.md` 为准；本页只做导航与速查。
> 维护规则：新增/移动模块、改预算、改角色基线时，**必须同步改本页**，否则下一个人（或下一个对话）会走错路。

---

## 1. 先确认三件事

1. **角色基线**：本机（`LAN`）= 主控机，`MENGYAN` = 被控机。
   - **一个软件 `LanRemote.exe`**：本机跑 `LanRemote.exe`（默认 controller，出界面）
   - MENGYAN 跑同一个 `LanRemote.exe --role=controlled --remember-role`（无界面，起被控服务）
   - `LanRemote.Agent.exe` 只是兼容外壳（服务安装/自更新/已部署路径用），能力与单 exe 完全同一份
   - 回环自测时两端同机，必须显式写 `--role`，别依赖默认值。
2. **身份写在哪**：`%LOCALAPPDATA%\LanRemote\role.json`（`RoleProfile`）。启动日志第一行就是身份，连错机器先看这一行。
3. **验收口径**：构建 0 错误 → `UnitTests` 全绿 → `run-bench` 六项指标对预算表。

---

## 2. 我要做什么 → 看哪里 → 改哪里 → 验什么

| 任务 | 先读 | 主要改 | 验证 |
| --- | --- | --- | --- |
| 改帧率档位 / 自适应阈值 | `SPEC.md §2.2 §6.1` | `Shared/Video/QualityLadder.cs`、`MainWindow.AdaptiveTick` | `UnitTests` + 60s 基准不掉档 |
| 改解码参数（hwaccel/滤波/格式） | `SPEC.md §3 §6.2`、`DECISIONS.md ADR-003` | `Decoding/H264Decoder.StartCore` | 真彩/非真彩各一轮，看是否黑屏 |
| 改呈现方式（上屏） | `DECISIONS.md ADR-002`、`SPEC.md §3` | `MainWindow.RenderPending/OnVideoSize` | 看「写图/显示/GC2」+ 界面巡检 |
| 改渲染尺寸策略 | `SPEC.md §4 §7 D4/D5` | `MainWindow.ResolveVideoSize` | 2560 与 1280 各一轮 |
| 改被控端采集/编码 | `MODULE-MAP.md §3 H2/H4` | `Capture/*`、`Encoding/H264Encoder` | 被控端心跳出帧数 ≥180/3s |
| 改协议/消息 | `SPEC.md §2.1 §6.3`（**不可改**） | `Shared/Protocol.cs`、`Messages.cs` | 两端握手成功 + 真彩开关 |
| 改角色装配（哪边起 UI、哪边起服务） | `SPEC.md §5`、`DECISIONS.md ADR-005` | `src\LanRemote.Client\Program.cs`、`Agent\AgentEntry.cs` | 同一 exe 两种角色各连一次 + 界面巡检 |
| 查历史性能数据 | `docs/perf/2026-12-11-video-optimization.md` | — | 对照 `docs/perf/result-*.txt` |
| 查"为什么不用某个方案" | `DECISIONS.md` | — | 别重开已否决的路线 |

---

## 3. 代码地图（文件级）

```
src\LanRemote.Shared          契约层，谁都不能反向依赖它
  Protocol.cs  Messages.cs  Features.cs  Discovery.cs  Log.cs
  Video\QualityLadder.cs      ★ 帧率档位纯策略（本轮新增）
  Roles\PeerRole.cs           ★ 角色解析（本轮新增）
  Roles\RoleProfile.cs        ★ 身份档案持久化（本轮新增）

src\LanRemote.Agent           被控端（控制台 + Windows 服务）
  AgentEntry.cs               ★ 被控能力入口（可被单 exe 直接调用，不再靠独立进程）
  Shim.cs                     ★ 兼容外壳：Main 一行转调 AgentEntry
  AgentOptions.cs             ★ 启动参数（含 --role）
  AgentSession.cs             ⚠ 71KB 中枢：采样/编码/发送/输入/心跳
  Capture\  Encoding\  Input\  Desktop\  Net\  SystemTools\  Service\

src\LanRemote.Client          主控端（WPF）
  Program.cs                  ★ 唯一入口：按 --role 装配 WPF 主控台 或 被控服务
  MainWindow.cs               ⚠ 4400 行上帝对象：连接/解码/呈现/输入/UI
  ClientSession.cs  VideoPipeline.cs  Decoding\H264Decoder.cs
  Ui\MainLayout.cs  Net\  Input\

tools\UnitTests               ★ 纯策略单测（无第三方依赖，退出码=失败数）
tools\TestSuite               端到端自动化（需真实被控端在线）
tools\SmokeTest               冒烟
docs\perf\run-bench.ps1       视频链路基准（改视频必跑）
```

★ = 本轮新增或改动　⚠ = 高风险文件，动之前先读 `MODULE-MAP.md §3`

---

## 4. 常用命令

```powershell
# 构建（0 错误即成功）
.\build.ps1 -Configuration Release

# 纯策略单测（必须全绿）
dotnet run --project tools\UnitTests -c Release

# 视频链路基准（-TrueColor 真彩 4:4:4；-MaxRender 渲染上限）
.\docs\perf\run-bench.ps1 -TrueColor $true -Seconds 40 -Tag 我的改动 -MaxRender 2560

# 被控端手动起（MENGYAN 上，同一个 exe）
LanRemote.exe --role=controlled --remember-role --token DEMO-2026 --fps 60 --capture dxgi

# 主控端手动连（本机，同一个 exe）
LanRemote.exe 127.0.0.1 8765 DEMO-2026
```

---

## 5. 当前状态（2026-12-11）

| 项 | 状态 |
| --- | --- |
| 构建 | ✅ 0 错误 |
| 单元测试 | ✅ 全绿（四组：帧率档位 / 尺寸策略 / 角色解析 / 身份档案） |
| 视频预算 §4 | 5/6 达标，**收包速率未达标**（D1） |
| 单 exe 双角色 | ✅ 已合并：同一 `LanRemote.exe` 按 `--role` 起主控台/被控服务，实测两种角色都能连（`SPEC.md §5`） |
| 待修缺陷 | D1 收包 26~52/s、D2 帧率爬坡（与 D1 同源）、D4 二次重采样、D5 4K 呈现上限 |
| 自更新 | 仍推 `LanRemote.Agent.exe`（走兼容外壳，可用）；改推单 exe 见 `SPEC.md §5.5` |

---

## 6. 给"下一个对话"的接手说明

在别的对话里继续这个项目时，开头贴这一段即可对齐：

> 项目 `D:\Program Files\DouBao\yuankong\LanRemote`。先读 `docs/architecture/INDEX.md` 与 `SPEC.md`。
> 只有一个产品 `LanRemote.exe`，本机（LAN）是主控机，MENGYAN 是被控机，角色靠 `--role` 与 `role.json` 决定；`LanRemote.Agent.exe` 只是兼容外壳。
> 改代码前对照 `SPEC.md §6`（可改/不可改）；改完必须 `build.ps1` + `UnitTests`，涉及视频还要跑 `run-bench` 至少 3 轮。

**不要做的事**：不要重新尝试 D3D9 呈现（`DECISIONS.md ADR-002`）；不要在 `DispatcherPriority.Render` 上投递渲染；不要把同步写解码器 stdin 加回来；不要把 `AgentSession` 和 `ClientSession` 硬合并成一个大类。

