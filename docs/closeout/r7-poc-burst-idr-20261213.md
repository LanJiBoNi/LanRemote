# R7 POC 突发主动催 IDR + 观测口径补全（2026-12-13）

> 本轮为纯客户端安全补丁，未跑真机、未打包、未部署被控端二进制；未 git add/commit/push。
> 证据基线：`docs/perf/matrix-res-044031.txt`、`matrix-fps-044647.txt`、`ab-decthread-3840x2160-044412.txt`；审计 `r6-fps-poc-dts-audit-20261213.md`。

## 闸门
- build Release `-m:1`：**0 错误 0 警告**。
- UnitTests：**PASS=298 FAIL=0**（R5/R6 基线 288 + 本轮新增 10 条 RefBurstPolicy 用例）。
- 约束遵守：未在本机起被控端、未连 8765 做真机会话；Shared 未引入 Win32/Process/UI/Drawing/Net.Sockets；协议线格式未改、`ProtocolInfo.Version` 未动；同一时刻仅一个构建/测试。

## 本轮背景（真机矩阵残余）
- 乒乓已消除：7 场景重建=0、全 Live、DTS=0、丢帧 0+0。
- 稳态残余 POC `Could not find ref with POC`：native 217、1440 261、3440 520、3840 360（res 044031 主日志 grep 计数）；3440/3840 解码 fps 40.2 / 32.5。
- 解码线程模型 A/B（slice/frame/single，`ab-decthread-3840x2160-044412.txt`）已排除线程模型为瓶颈。

## 落地内容

### 1. POC 突发 → 主动催 IDR
- **Shared 纯策略** `src/LanRemote.Shared/Video/RefBurstPolicy.cs`：
  - 滑动窗口 `WindowMs=1000`、阈值 `Threshold=12`、冷却 `CooldownMs=1500`；
  - 窗口内累计 POC 增量 ≥ 阈值且距上次请求超过冷却期 → 允许请求 IDR；计数被重建/清队归零（负增量）时累计窗口一并复位；`Reset()` 供会话/解码器重建复位。
  - 初值依据：稳态零散 POC 不打扰（<12/1s）；1s 内 12 条以上说明当前 GOP 已被打断、靠后续 P 帧救不回来；1500ms 冷却防止 IDR 风暴（与现有 800ms 关键帧节流同方向，取更保守值）。
- **解码器计数** `src/LanRemote.Client/Decoding/H264Decoder.cs`：
  - 新增 `MissingRefCount`（Interlocked long，只读快照不清零）；stderr 行含 `Could not find ref` 时 +1；`FlushInput()` 时清零；进程重建为新实例天然归零。
- **管线看门狗** `src/LanRemote.Client/VideoPipeline.cs`：
  - 看门狗每 200ms 读 `MissingRefCount` 增量，交 `RefBurstPolicy.ShouldRequestIdr` 判定；触发后走现有 `RaiseNeedKeyframe()`（不直接碰会话），记 Warn 日志；`Stop()` / `RestartDecoder()` 复位策略。
- **统计行观测**：管线 `MissingRefSnapshot` 只读快照；主统计行新增 `POC=<累计>`（不清零），与 `重复pts=` 并列（`MainWindow.cs:5474` 一带）。

### 2. runner 扩展
- `docs/perf/matrix-res.ps1` v3：新增 `-FpsList @(30,60)` 参数，跑分辨率×帧率组合矩阵；归档名带 `fps<档>`，计数/回执等待/归档口径沿用 v2；`matrix-fps.ps1` 保持现状未动。

## 跳过项及原因（队列参考帧保护）
**本轮未落** `ClientSession.EnqueueVideo` 的「IDR + 其后 2 帧不被队满挤掉」保护。
- 评估：队列深度仅 3，队满时被挤的最老帧在稳态下通常是 IDR 之前的旧 P 帧，IDR 与其后 2 帧位于队列后部，本就不在挤出顺位；保护改动需把队列条目从 `(byte[], int)` 扩成带保护标记的结构，并同步改 5 处出队/回收路径（消费线程、flush、重连两处），回归面覆盖 resync/flush/重连多条链路，而边际收益偏小。
- 风险大于收益，按任务要求跳过、不硬塞；列为后续可选优化，待客户端队列水位/丢帧路径再评估。

## 单测覆盖（RefBurstPolicy，10 条）
- 增量不足阈值不触发；超阈值触发；冷却期内不重复催；冷却期外可再次触发；重建归零（负增量）不触发；归零后零散增量不触发；窗口过期累计重起；`Reset()` 后回到初始态。
- 既有 288 条用例无回归。

## 改动文件清单（本轮）
- `src/LanRemote.Shared/Video/RefBurstPolicy.cs`（新增，纯策略）
- `src/LanRemote.Client/Decoding/H264Decoder.cs`（MissingRefCount 计数 + FlushInput 清零）
- `src/LanRemote.Client/VideoPipeline.cs`（突发策略接入看门狗 + 快照 + 复位）
- `src/LanRemote.Client/MainWindow.cs`（主统计行补 `POC=` 快照）
- `tools/UnitTests/Program.cs`（RefBurstPolicy 10 条用例）
- `docs/perf/matrix-res.ps1`（v3：FpsList 组合矩阵）

## 未闭合 / deploy-blocked
- POC 根因仍未在客户端侧闭合：编码器侧参考帧完整性、NVENC slices=4 与参考帧冲突、IDR 周期/AU 完整性、码控爬坡，必须新 Agent bundle 上机复核；旧端采集/编码 μs 遥测为 0，无法核对采集编码耗时。
- 144 档收包先腰斩（61/s，旧 136/s），主因在采集/编码侧；本轮客户端补丁不改变该判断。
- 待真机复测：本补丁对稳态 POC 计数、3440/3840 解码 fps 的实际改善，由主代理协调矩阵取证；本轮未刷新 `_pkg\test-20261213\Client` 包。
- 历史挂起项不变（SPS 实测尺寸回传、Stats/ControlAck Remaining 兜底、0μs 路径、码率自适应、S5a 排队环、chroma 振荡、Hz 口径等）。
