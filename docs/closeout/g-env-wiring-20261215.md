# 三层环境自适应接进主链路（探测 → 决策 → 兜底）· 收口记录

- 仓库：`D:\Program Files\DouBao\yuankong\LanRemote`，分支 `feat/p0abc-p1de-heal-20261212`
- 起点：`7ebd623`（三层组件 + 45 条矩阵单测，**未接主链路**）
- 本轮边界：只做"接进主链路 + 可回退"。只本地提交，不推 gitee、不部署、不碰被控端 MENGYAN。
  不在本轮：D3 进程内 NVENC、C 组、B3/B4、打包、50 档回归。
- 闸门：`dotnet build LanRemote.sln -c Release` → 0 警告 0 错误；`UnitTests.exe` → **434 PASS / 0 FAIL / EXIT=0**
  （基线 317 + 矩阵 45 + 本轮接线 72）。
- 独立只读审查：无 P1；3 条 P2、6 条 P3 已按结论处理（见第八节）。

## 一、改动清单

| 文件 | 类型 | 改了什么 |
| --- | --- | --- |
| `src/LanRemote.Agent/Encoding/EnvAdaptation.cs` | 新增 | 接线层：三个独立开关、探测整体超时、①②③ 决策链日志、生效/回退锁存、编码器顺序纯策略、重复适配器提示、"本机无该后端"如实标注 |
| `src/LanRemote.Agent/Encoding/H264Encoder.cs` | 改动（小） | 构造时（**锁外**）预热决策；`TryStartCandidates` 里按计划后端前置候选顺序，首选启动失败即 `Rollback` 回退 |
| `src/LanRemote.Agent/Encoding/EnvironmentProbe.cs` | 改动（缺陷修复） | `CreateDXGIFactory1` + 正确 IID、`QueryVideoMemoryInfo` 槽位 14、NVML 功耗上限回退、降频位掩码可读化、`AcquireNextFrame` 500→200ms、未持帧不 `ReleaseFrame` |
| `src/LanRemote.Agent/Encoding/EncodingPlanBuilder.cs` | 改动（一行） | `ResolveFfmpegName` → 公开 `FfmpegName`（接线层要按编码族翻译类别） |
| `tools/UnitTests/EnvWiringTests.cs` | 新增 | 接线契约单测 72 条（开关组合、超时、兜底不接管、回退锁存、一次性、HEVC 映射、重复适配器、gdi≠兜底、后端无候选） |
| `tools/UnitTests/Program.cs` | 改动（2 行） | 把 `EnvWiringTests.Run()` 的失败数并入退出码 |

`AgentSession.cs` / `Protocol.cs` / `MainWindow.cs` 一行未动。

## 二、三个独立开关（任一关掉都退回接入前的样子）

| 开关 | 默认 | 关掉之后 |
| --- | --- | --- |
| `LANREMOTE_ENV_PROBE` | 1（开） | 一次都不碰 DXGI/NVML/注册表，环境为空 → 不出计划 → 完全按原链路 |
| `LANREMOTE_ENV_PLAN` | 1（开） | 照常探测，但不出计划 → 完全按原链路 |
| `LANREMOTE_ENV_FALLBACK` | 0（关） | 兜底计划（gdigrab + 软编）只进日志，**不**落到在跑的链路 |
| `LANREMOTE_ENV_TIMEOUT_MS` | 800（夹 50..5000） | 探测整体超时：到点就走人，落保守环境，不阻塞起流 |

非法取值一律"告警 + 回落默认"，不猜用户想表达什么（单测 ⑫ 锁死）。

## 三、接线只做两件事

1. **取一次决策**：`H264Encoder` 构造时（`_gate` 之外）预热 `EnvAdaptation.Active.EnsureDecision()`，
   进程内只算一次（切档 / 重建管道不重探，单测 ⑨ 用调用计数锁死）。
   不在 `_gate` 内做这次长等待——否则 `Stop/Dispose/TryUpdateQuality/RequestKeyframe` 会排到探测后面。
2. **编码器候选顺序**：计划后端前置，其余保序去重；首选真起不来就 `Rollback(原因)`，
   回退后本次进程锁存"不再干预链路"（单测 ⑥⑦⑩⑪）。

刻意**不**接管的两件事，以及理由：

- **采集路径（ddagrab / gdigrab）不切换，只记录对照。** 采集路径由会话按虚拟屏/物理屏实测决定；
  把跑得好的 ddagrab 换成 60Hz 上限的 gdigrab 是最典型的静默降级。等有真机证据再切。
- **码率/像素参数不动。** 已由 `LANREMOTE_SPATIAL_AQ / AQ_STRENGTH / MULTIPASS / GOP_MODE` 实测组管着，
  计划再改一遍只会打架。

## 四、真机证据（本机 LAN，只读探测：未建会话、未起被控端、未连任何对端）

修复前（本轮第一次冒烟，暴露整条探测形同虚设）：

```
[环境] ① 探测：兜底（探测异常：CreateDXGIFactory 失败 HRESULT=0x80004002，退回 gdigrab + 软编）用时 15ms
[环境] 决策链 探测=兜底 · 决策=GdiGrab+Software+Realtime · 生效=未改链路
```

`0x80004002 = E_NOINTERFACE`：`CreateDXGIFactory` 只认 `IID_IDXGIFactory`（7B7166EC…），
代码拿 `IID_IDXGIFactory1`（770AAE78…）去要，必然失败。矩阵单测全用替身，所以上一轮看不出来。

修复后（同一台机器，真实读数）：

```
[环境] 开关 探测=开/决策=开/兜底接管=关/超时=800ms
[环境] 范围：本次进程只探一次、运行期不重探（后端/显存/拓扑变化不会自动刷新）
[环境] ① 探测：适配器 4 块（物理 3/虚拟 0/软件 1）、主屏归属 #0、后端 Nvenc,MediaFoundation,Software、
        显存 0/11175MB、功耗 223/250W、HAGS=True、会话 远程=False/虚拟屏=False、物理 3440×1440，用时 391ms
[环境]    适配器·#0 Nvidia/PhysicalDiscrete 11943MB 'NVIDIA GeForce RTX 5070' ←主屏
[环境]    适配器·#1 Nvidia/PhysicalDiscrete 11943MB 'NVIDIA GeForce RTX 5070'
[环境]    适配器·#2 Nvidia/PhysicalDiscrete 11943MB 'NVIDIA GeForce RTX 5070'
[环境]    适配器·#3 Other/Software 0MB 软件 'Microsoft Basic Render Driver'
[环境]    提示：有 2 块适配器的「描述+厂商+显存」与其它适配器完全一致，多半是虚拟屏驱动（IddCx）冒充主机显卡上报
[环境] ② 决策：因为 主屏归属=独显 → 选 DdaGrabLuidLocked + Nvenc，优先级 realtime
[环境]    理由·主屏归属=独显且硬件后端可用 → 独显 DDA，按 LUID 锁定适配器
[环境]    理由·编码后端按存在性排序取第一个：Nvenc 实测可加载 → 选用 Nvenc
[环境]    理由·未命中 high 条件（HAGS=True，vram 占用比 0.00）→ 优先级 realtime
[环境]    理由·功耗水位正常（draw/limit=0.89，阈值 0.95）→ 不主动下调
[环境] ③ 生效：计划后端 Nvenc → 编码器候选预置 h264_nvenc（排在原顺序之前，起不来即回退）
[环境]    采集路径：计划建议 DdaGrabLuidLocked；实际由会话按虚拟屏/物理屏实测决定（本轮只记录对照，不切换）
[环境] 决策链 探测=成功(391ms) · 决策=DdaGrabLuidLocked+Nvenc+Realtime · 生效=编码器顺序前置 · 开关[…] · 总耗时 404ms
[环境] ③ 生效：编码器候选 h264_nvenc → h264_qsv → h264_amf → libx264 预置为 h264_nvenc → h264_qsv → h264_amf → libx264
```

最后两行是**默认等价性的自证**：这台机器上计划后端本来就排第一，重排后顺序逐字不变 —— 接入前后 argv 一致。

复核机旁证（WMI）：`MuMu Virtual Display Adapter` + `GameViewer Virtual Display Adapter` + `NVIDIA GeForce RTX 5070`
—— 两个 `ROOT\DISPLAY` 虚拟屏驱动在 DXGI 里冒用了 5070 的名字和 11943MB 显存，于是"一块 5070 被枚举成三块"。

## 五、顺带修掉的探测层缺陷（都会让决策拿到假数据）

| # | 缺陷 | 后果 | 修法 |
| --- | --- | --- | --- |
| 1 | `CreateDXGIFactory` + `IID_IDXGIFactory1` | `E_NOINTERFACE`，**整条探测永远落兜底** | 改 `CreateDXGIFactory1` |
| 2 | `IID_IDXGIAdapter1` / `IID_IDXGIAdapter3` 两个 GUID 是错的 | `SOFTWARE` 标记永远读不到（WARP 被当物理卡）；显存永远 0 | 改成规范值 `29038F61-…` / `645967A4-…` |
| 3 | `QueryVideoMemoryInfo` 取槽位 12 | 实际是 `RegisterHardwareContentProtectionTeardownStatusEvent`，驱动可能往空指针写 cookie；显存读不到 | 改槽位 **14** |
| 4 | 功耗上限只读 `nvmlDeviceGetPowerLimit` | 消费级驱动常年 `NOT_SUPPORTED` → 上限恒 null → 功耗墙那层永远跳过 | 按 `PowerManagementLimit → EnforcedPowerLimit → PowerLimit` 逐个试 |
| 5 | 降频原因只打原始 hex | 现场没人看得懂 `0x400` | 位掩码翻译成 `gpu-idle/sw-power-cap/hw-thermal…`，未知位保留 hex |
| 6 | `AcquireNextFrame` 等帧 500ms | 桌面不动时白等半秒 | 200ms（真正兜底是接线层整体超时） |
| 7 | 未持帧也调 `ReleaseFrame` | 多余 COM 调用 + 错误码被吞 | 用 `acquired` 标记控制 |

## 六、回退手册（现场怎么退）

| 想退到哪 | 操作 | 现象 |
| --- | --- | --- |
| 完全退回接入前 | `LANREMOTE_ENV_PROBE=0` | 不探测，编码器顺序与 argv 与接入前逐字一致 |
| 保留探测、不改链路 | `LANREMOTE_ENV_PLAN=0` 或 `LANREMOTE_ENV_FALLBACK=0`（默认） | 只有日志，没有行为变化 |
| 运行时自动回退 | 不需要操作 | 计划首选编码器启动失败 → `[环境] ③ 回退：<编码器> 启动失败` → 后续按原顺序，本次进程不再干预 |
| 超时兜底不落实流 | 默认即是 | 探测失败/超时 → 计划退 gdigrab+软编，`兜底=关` → 只记录，实流保持原链路 |

## 七、本轮未解决（下一轮交接）

| 级别 | 事项 | 证据 |
| --- | --- | --- |
| P2 | `Vram.CurrentUsageBytes` 恒读 0 → "占用比 >0.85 → high"规则在真机不触发 | 真机 `显存 0/11175MB`；需查 `QueryVideoMemoryInfo` 段组/时机，与 nvidia-smi 对照 |
| P2 | IddCx 虚拟屏驱动冒充物理卡 → 适配器计数虚高（1 块 5070 被算成 3 块） | WMI vs DXGI 名单对照；本轮只加提示日志，未改分类；正解是 LUID ↔ `QueryDisplayConfig`/`EnumDisplayDevices` 取证 |
| P2 | 首次接线 391ms 仍在起流关键路径上（虽已移出 `_gate`，进程内一次） | 首次 391ms / 第二次 257ms；建议改到 Agent 进程启动时后台预取 |
| P3 | `EnvDecision` 可变字段对外暴露，`Chain` 是 `List` | 目前无外部读取者；要对外暴露前先冻结为只读快照 |
| P3 | `ProbeVram` 二次 `CreateDXGIFactory1` + 全量枚举，与 `ProbeCore` 重复 | 属 391ms 的一部分；可复用已枚举的 adapter 指针 |
| P3 | 采集"建议 vs 实际"仍靠跨行拼接对照 | 建议最终起流日志带一行"计划后端 / 实际后端 / 采集通道" |

## 八、只读审查结论与处置

审查报告：`C:\Users\Lan\DouBao\chats\2026-12-15\new-chat\artifacts\三层接线-只读审查-20261215.md`
（IID 与 8 组 vtable 槽位已逐条对照 Windows SDK 头文件核验一致；无 ABBA 死锁；回退闭合。**无 P1**。）

| 编号 | 结论 | 处置 |
| --- | --- | --- |
| P2-1 | `EnsureDecision` 在 `H264Encoder._gate` 内同步等待探测 | **已修**：改到构造时锁外预热，起流只读字段 |
| P2-2 | `ShapeOrder` 锁外读 `Applied/Plan`，并发回退窗口可读到旧状态 | **已修**：判定与取名字全部收进 `_gate` |
| P2-3a | 成功探测但判 gdi 采集被当成兜底，日志措辞会误导 | **已修**：兜底判定只看"探测失败/超时"，gdi 建议改为"保守建议，不是兜底"（单测 ⑭） |
| P2-3b | MF 后端在候选表里没有 → 顺序不动但无说明 | **已修**：`PlanBackendUnavailable` 如实写"未改链路(本机候选无该后端)"（单测 ⑮） |
| P3-a | 回退后会话诊断里的 summary 未刷新 | **已修**：回退后补一条刷新后的决策链 |
| P3-b | 适配器明细 8 块上限 | **已修**：上限放到 12，超出退化为"另有 N 块未逐条列出" |
| P3-c | 采集建议未与最终起流日志联动 | 未修，记入第七节 |
| P3-5 | 未持帧仍 `ReleaseFrame` | **已修**：`acquired` 标记控制 |
| P3-6 | 运行期不重探缺固定说明 | **已修**：决策链固定一行"本次进程只探一次、运行期不重探" |
| P3-1 / P3-2 / P3-4 | 超时遗留线程 COM 兜底释放、决策对象只读化、显存重复枚举 | 未修，记入第七节 |
