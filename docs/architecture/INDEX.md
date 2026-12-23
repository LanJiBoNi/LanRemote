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
3. **验收口径**：构建 0 错误 → `UnitTests` 全绿 → `run-bench` 六项指标对预算表；性能结论附 `result-*.txt`、功能结论附截图/日志行，场景 A（回环）/场景 B（真机）分开阈值（详见 §5 与 `SPEC.md §8`）。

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
| 改角色装配（哪边起 UI、哪边起服务） | `SPEC.md §5`、`DECISIONS.md ADR-005` | `src\LanRemote.Host\Program.cs`、`Agent\AgentEntry.cs` | 同一 exe 两种角色各连一次 + 界面巡检 |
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
  Roles\CapabilityPolicy.cs   ★ 被控端能力闸门（默认全开；--no-*/--view-only 收窄，能力位与收包判定同源）
  Roles\AuthRateLimiter.cs    ★ 连接码失败限流（同来源连续失败 5 次后指数退避，成功清零）
  Roles\SourceAddressPolicy.cs ★ 来源地址策略（默认仅私网/本机/组网来源可连）

src\LanRemote.Agent           被控端（控制台 + Windows 服务）
  AgentEntry.cs               ★ 被控能力入口（可被单 exe 直接调用，不再靠独立进程）
  Shim.cs                     ★ 兼容外壳：Main 一行转调 AgentEntry
  AgentOptions.cs             ★ 启动参数（含 --role / --no-* / --view-only / --allow-public-source）
  AgentSession.cs             ⚠ 中枢（3549 行）：主流程/管线/接收；已拆出 Diagnostics / Input / Clipboard / Cleanup partial
  AgentSession.*.cs           ★ P1 拆分：诊断采样、输入记账与卡键看门狗、剪贴板、退出兜底
  Capture\  Encoding\  Input\  Desktop\  Net\  SystemTools\  Service\

src\LanRemote.Client          主控端（WPF 类库）
  MainWindow.cs               ⚠ 主窗口（3409 行）：构造/渲染/文件/画质；已拆出 8 个 partial
  MainWindow.*.cs             ★ P2 拆分：Hotkeys / Appearance / Devices / Diagnostics / Input / KeyboardHook / DisplayOutput / SystemControl
  Net\DeviceStore.cs          控制端配置；Token 经 ProtectedToken 用 DPAPI 加密落盘（兼容旧明文）
  Net\ProtectedToken.cs       ★ 连接码 DPAPI 保护与 JSON 转换器
  ClientSession.cs  VideoPipeline.cs  Decoding\H264Decoder.cs
  Ui\MainLayout.cs  Net\  Input\

src\LanRemote.Host             ★ 唯一入口薄壳（产物名 LanRemote.exe）：只做角色解析与装配，引用 Client + Agent
  Program.cs                  ★ 按 --role 起 WPF 主控台或 AgentEntry；Client/Agent 互不引用

tools\UnitTests               ★ 纯策略单测（无第三方依赖，退出码=失败数）
tools\ArchTests               ★ 架构护栏（分层依赖 + 大文件行数棘轮，退出码=失败数）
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

# 架构护栏（必须全绿：Shared 零依赖 / Agent 不依赖 Client / 上帝类只许降不许涨）
dotnet run --project tools\ArchTests -c Release

# 视频链路基准（-TrueColor 真彩 4:4:4；-MaxRender 渲染上限）
.\docs\perf\run-bench.ps1 -TrueColor $true -Seconds 40 -Tag 我的改动 -MaxRender 2560

# 被控端手动起（MENGYAN 上，同一个 exe）
LanRemote.exe --role=controlled --remember-role --token DEMO-2026 --fps 60 --capture dxgi

# 主控端手动连（本机，同一个 exe）
LanRemote.exe 127.0.0.1 8765 DEMO-2026
```

---

## 5. 当前状态（2026-12-12 归位）

> 台账口径与 `SPEC.md §7`、`融合分批计划 §1.2` 一致：D1–D13 + T1/T2/T3；状态分已完成 / 进行 / 未测 / 不支持 / 另一 Agent 处理中。D4/D5/D6/D7 归另一 Agent，结论以其批次为准，本页不写已修/未修。

| 项 | 状态 | 证据 / 落点 |
| --- | --- | --- |
| 构建 | ✅ 0 错误 | 仅 2 个已知警告：`Agent/AgentSession.cs:72-73` 未使用字段 `_stallSeconds`/`_stallHeals` |
| 单元测试 | ✅ 全绿（含 `CapabilityPolicyTests`、`AuthRateLimiterTests`、`SecurityHardeningTests`） | `tools/UnitTests`；`tools/ArchTests` 全绿 |
| 被控端能力闸门 | ✅ 已落地（默认全开 = 历史行为；`--no-input/--view-only/--no-file-transfer/--no-display-mode/--no-self-update/--no-audio` 可单独收窄） | `Shared/Roles/CapabilityPolicy.cs`、`AgentOptions.ToCapabilityPolicy()` |
| 角色宿主拆壳（P0-3） | ✅ 已落地：新增 `LanRemote.Host` 薄壳（产物仍为 `LanRemote.exe`），Client 改类库且不再引用 Agent，装配只留 Host | `src/LanRemote.Host/`、`LanRemote.sln`、`build.ps1`；ArchTests 分层规则 |
| 先鉴权后抢占 + 错码限流 | ✅ 代码落地 + 单测绿；真机 MENGYAN 抢占回归待跑（未鉴权连接不再顶掉在线会话） | `AgentServer.OnSessionAuthenticated`、`Shared/Roles/AuthRateLimiter.cs` |
| T2 网络加固 | ✅ 三项全部落地：仅私网来源（`SourceAddressPolicy`，`--allow-public-source` 排障例外）+ 错码限流 + `client.json` 连接码 DPAPI 加密（旧明文兼容读取、再保存自动加密）；单测覆盖 | `Agent/AgentServer.cs`、`Shared/Roles/SourceAddressPolicy.cs`、`Client/Net/ProtectedToken.cs`、`DeviceStore.cs` |
| P1 拆 AgentSession | 进行：已按能力拆出 Diagnostics/Input/Clipboard/Cleanup partial（3969→3549 行），主流程与管线仍待继续拆 | `Agent/AgentSession*.cs`；棘轮 ≤3549 |
| P2 拆 MainWindow | 进行：已拆出 8 个 partial 模块（Hotkeys/Appearance/Devices/Diagnostics/Input/KeyboardHook/DisplayOutput/SystemControl，6071→3409 行），构造函数与渲染/文件/画质仍在主文件 | `Client/MainWindow*.cs`；棘轮 ≤3409 |
| 测试硬规则守卫 | ✅ 脚本化：`run-bench.ps1` 在 LAN 上默认拒绝起被控端（需显式 `-AllowLocalAgent`）；`TestSuite`/`SmokeTest` 在 LAN 上拒绝回环目标（需 `--allow-local`）；GUI 测试窗口启动期即校正到副屏（X≥3500） | `docs/perf/run-bench.ps1`、`run-real.ps1`、`tools/TestSuite`、`tools/SmokeTest` |
| 视频预算 §4 | 5/6 达标，**收包速率未达标**（D1） | `SPEC §4`；`docs/perf/result-*.txt` |
| 单 exe 双角色 | ✅ 已合并：同一 `LanRemote.exe` 按 `--role` 起主控台/被控服务，实测两种角色都能连（`SPEC.md §5`） | `Host/Program.cs`、`Agent/AgentEntry.cs`、`Agent/Shim.cs:9` |
| D1 收包 26~52/s | 进行（计数器口径修复中，定性未闭合） | `Agent/AgentSession.cs` 发送循环；`Client/ClientSession.cs` |
| D2 帧率爬坡 | 进行（与 D1 同源） | `Agent/AgentSession.cs`；`MainWindow.AdaptiveTick` |
| D3 自适应断崖 | ✅ 已完成（连续档 45/50/40） | `Shared/Video/QualityLadder.cs` + 纯策略单测 |
| D4 二次重采样 | 另一 Agent 处理中 | `Encoding/H264Encoder.cs` 端侧缩放链；`MainWindow.ResolveVideoSize` |
| D5 4K 呈现上限 | 另一 Agent 处理中 | `MainWindow.RenderPending`；`Decoding/H264Decoder.cs` |
| D6 物理屏熄不掉 | 另一 Agent 处理中 | `SystemTools/DisplayTopology.cs`、`VirtualScreen.cs`、`PowerControl.cs` 息屏段 |
| D7 虚拟屏花屏 | 另一 Agent 处理中 | `Capture/ScreenCapture.cs`；`SystemTools/VirtualScreen.cs` |
| D8 4:4:4 偶发卡顿 | 未根治（复现过一次；兜底软编禁 4:4:4 + 延迟看门狗） | `Encoding/H264Encoder.cs`；`AgentSession.cs` |
| D9 统计三项恒 0 | 进行（计数器口径修复中） | `AgentSession.cs:1155-1157` |
| D10 UAC 安全桌面 | 未测 / 范围待定（D0 未拍板）：画面可见，点击/注入不可用 | `Input/InputInjector.cs`；`Desktop/SecureInputAgent.cs` |
| D11 游戏内注入 | 未测 / 范围待定（D0 未拍板）：VHF 未加载，卡点 Secure Boot / 测试签名 / ACE | `tools/VirtualHid/*`；`Input/Hid/*` |
| D12 控制台抢占 | 未实测 | `Agent/ConsoleSupport.cs`；`Host/Program.cs`；`Agent/AgentEntry.cs` |
| D13 自更新推包 | 进行：走 shim 可用，未改推单 exe | `Client/ControlCenter.cs:349`；`Agent/SelfUpdater.cs`、`ClientPackage.cs` |
| T1 常规 5 项 | 未做（待办） | 见分批计划 §1.2 |
| T2 网络加固 | ✅ 已完成（私网来源校验 / 错码限流 / 连接码 DPAPI；旧明文兼容迁移） | `SourceAddressPolicy.cs`、`AuthRateLimiter.cs`、`ProtectedToken.cs`、`AgentServer.cs` |
| T3 真虚拟显示器路线 | 另一 Agent 处理中 / D0 决策待定；现成 VDD 试用目录为历史部署路径 `E:\Agent\vdd`（非源码位置） | `SystemTools/VirtualScreen.cs` |
| 自更新 | 仍推 `LanRemote.Agent.exe`（走兼容外壳，可用）；改推单 exe 见 `SPEC.md §5.5`（D13） | — |

### 验收口径（一轮一证据）

- **性能结论**必须附 `docs/perf/result-*.txt` 文件名（含 Tag、场景、取值段）；**功能结论**必须附截图（`docs/*.png`）或日志行（文件:行 / 日志片段）。
- **单轮数据不作结论**；视频/呈现改动至少 3 轮连击（不同 Tag）+ 全量界面巡检。
- **场景 A（回环基准，127.0.0.1）与场景 B（真机交付，LAN ↔ MENGYAN）分开阈值**，不得用回环数据替代真机达标；场景 B 阈值待首轮真机跑完按实测收敛。
- 源码唯一位置：`D:\Program Files\DouBao\yuankong\LanRemote`；文档中 `E:\Agent` 等为历史部署路径，不是源码位置。

---

## 6. 给"下一个对话"的接手说明

在别的对话里继续这个项目时，开头贴这一段即可对齐：

> 项目 `D:\Program Files\DouBao\yuankong\LanRemote`。先读 `docs/architecture/INDEX.md` 与 `SPEC.md`。
> 只有一个产品 `LanRemote.exe`，本机（LAN）是主控机，MENGYAN 是被控机，角色靠 `--role` 与 `role.json` 决定；`LanRemote.Agent.exe` 只是兼容外壳。
> 改代码前对照 `SPEC.md §6`（可改/不可改）；改完必须 `build.ps1` + `UnitTests`，涉及视频还要跑 `run-bench` 至少 3 轮。

**不要做的事**：不要重新尝试 D3D9 呈现（`DECISIONS.md ADR-002`）；不要在 `DispatcherPriority.Render` 上投递渲染；不要把同步写解码器 stdin 加回来；不要把 `AgentSession` 和 `ClientSession` 硬合并成一个大类。

