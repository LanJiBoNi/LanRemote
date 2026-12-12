# v1.1.9 会话致死回归修复 + 连催关键帧 60s 回归取证

- 日期：2026-12-12 22:09~22:19（真机被控端 MENGYAN 192.168.31.8，控制端工装 LAN `tools\CloseoutCheck`）
- 触发事件：用户复测判定「比之前任何一次都差」；22:09:07 会话直接死（`会话异常: InvalidOperationException: No process is associated with this object.` → 客户端 5 包/s、解码 0.2fps）
- 结论：**根因是"清理路径对已 Dispose 的 Process 句柄取 .Id"**，异常沿 `RequestKeyframe → ReceiveLoop → Run` 外泄把会话打死。已改为 pid 先落 int、整段异常降级为 WRN；关键帧请求不再在收包线程里重启/杀进程。真机 60s 连催回归：**60/60 秒全部达标（59~62fps vs 目标 60），会话存活，ffmpeg 计数 MAX=1**。

## 1. 三条根因（按现场栈逐条坐实）

| # | 现场证据 | 根因 | 后果 |
|---|---|---|---|
| A | `22:09:07.120 会话异常: InvalidOperationException ... at Process.get_Id() at H264Encoder.CleanupProcess at StopProcessLocked at RequestKeyframe at ReceiveLoop at Run` | `CleanupProcess` 在 `proc.Dispose()` **之后**仍执行 `LivePipes.TryRemove(proc.Id, …)`；句柄一旦 Dispose，连 `get_Id` 都抛 `No process is associated with this object.` | 异常跑到收包线程 → `会话异常` → Run 退出 → 客户端 5 包/s、解码 0.2fps，之后 `孤儿清理回收 1 个`、连接结束 |
| B | `22:07:42 虚拟屏 gdigrab 启动失败：No process is associated with this object.` → `切档后重建管线失败`，但日志打 `结果=成功`、`保帧=False` | ① 新管道注册后 300ms 的 `proc.WaitForExit(300)` 撞上别路径已 Dispose 的同一 Process 对象，异常被当成"启动失败原因"上报；② `ApplyDisplayMode` 里 `RebuildPipeline` 抛异常只置 `_rebuildRequested=true`，**没有回写 ok** | 判定层面把失败记成成功；控制端收到 ok=true，实际管线没起来 |
| C | 同段 `抓屏=GDI 3秒出帧=77`、`S1采集=30558/39439/39439/39439us` | `StartPipeline` 里虚拟屏 gdigrab 失败只 `Log.Warn` + `Dispose`，然后**继续往下走到 `.NET GDI 喂帧` 兜底** | 虚拟屏档静默降级到 GDI，单帧采集 30ms，物理上不可能 60fps；用户看到的"切了分辨率帧率掉一半" |

附带发现（本轮实测新增）：关键帧"饿 IDR"的判定用了**请求次数**而不是"IDR 是否真的在流"，导致每被催 3 次就整条管道重建一次，真机表现为**每 3 秒掉一次帧（60 → 36）**，而画面本身没坏。

## 2. 修复点（文件:行，不含源码）

| 文件 | 位置 | 改法 |
|---|---|---|
| `src\LanRemote.Agent\Encoding\H264Encoder.cs` | `CleanupProcess` 825 | pid 在任何 Dispose 之前先落到 `int`；`proc.Id` 只在 try 里取；整段（含 `proc.HasExited` / `WaitForExit` / `Kill` / `Dispose` / 台账移除 / Job 释放）双层 try/catch，异常一律 `Log.Warn` 后继续，**绝不外泄到收包线程** |
| 同上 | `ProcAlive` 165（`IsAlive` 用它） | 新增安全探活：`HasExited` 抛异常一律按"进程已不在"处理，不再让句柄异常从 `IsAlive`/`WaitPackets` 冒出去 |
| 同上 | `TryStartProcess` 568 | `proc.WaitForExit(300)` 单独 try/catch；句柄失效按"启动失败（或被其他路径收掉）"处理，不再把 `No process is associated…` 当成建屏失败原因 |
| 同上 | `RequestKeyframe` 352 | **删掉重启**（原 `StopProcessLocked()+StartProcessLocked()`）。现在只做两件事：① 2.5s 内确有真 IDR 出流 → 请求视为冗余直接返回；② 否则计数，6s 内满 3 次 → 记 `KeyframeStarvedTicks`，由会话层看门狗在管道门外做**一次**受控重建（失败如实记 FAIL） |
| 同上 | `EmitPacket` 744 / `LastStartError` / `KeyframeStarvedTicks` 394 | 记录"最近一次真 IDR 交付时刻"、暴露启动失败原因给会话层；新管道启动时清零，避免继承上一条管道的 IDR 证据 |
| `src\LanRemote.Agent\AgentSession.cs` | `StartPipeline` 651/661 | 虚拟屏档 gdigrab 失败**抛出**（`虚拟屏 gdigrab 启动失败：<真实原因>`），禁止落到 GDI 兜底；抛错带 `LastStartError` 原文 |
| 同上 | `ApplyDisplayMode` 2358~2384 | 建屏后重建失败 → `ok=false` + `[切档] FAIL ...`；并**恢复原拓扑**（退出超级屏、物理屏接回、按原生重建一次），恢复也失败时留 `[切档] FAIL 且恢复原拓扑失败`，ack 回执带真实原因 |
| 同上 | `VideoWatchdogLoop` 1493 | 新增"饿 IDR 受控重建"分支（重建成功/失败都打 `[视频自愈]`，失败计入 P0-C 失败计数） |
| `tools\CloseoutCheck\Program.cs` | 新 `idr` 模式（116 行增量） | 每 N ms 请求一次关键帧，按秒记录收包数/达标/会话存活，输出 `IDR|…` 与 `IDR-SUMMARY|…` |
| `src\LanRemote.Shared\VersionStamp.cs` | `Version` | 1.1.7 → 1.1.8（保命修复）→ **1.1.9**（+关键帧冗余判定）|

## 3. 回归证据

### 3.1 连催关键帧 60s（`CloseoutCheck idr 192.168.31.8 8765 LAN2026 60 1000`，v1.1.9）

逐秒全文：`docs\closeout\idr-60s-v19-20261212.txt`

| 指标 | v1.1.8（只修崩溃） | **v1.1.9（+关键帧冗余判定）** |
|---|---|---|
| 会话是否存活 | 存活（无异常） | **存活** |
| 60s 收包 fps 区间 | 35~61（每 3 秒掉到 ~36） | **59~62** |
| 不达标秒数（±10% = 54~66） | **20 / 60** | **0 / 60** |
| 触发管道重建次数 | 约 19 次（每 3 秒一次） | **0**（IDR 本就在 1s GOP 内自然出流，请求按冗余忽略） |

逐秒样例（v1.1.9）：
原文摘录（v1.1.9，逐秒全文见证据文件）：
```
[  6083ms] IDR|sec=1 |recv=59|target=60|fpsOk=True|alive=True|lastFrameAge=2ms |at=22:17:40
[  8086ms] IDR|sec=3 |recv=60|target=60|fpsOk=True|alive=True|lastFrameAge=8ms |at=22:17:42
[ 64181ms] IDR|sec=59|recv=59|target=60|fpsOk=True|alive=True|lastFrameAge=22ms|at=22:18:38
[ 65183ms] IDR|sec=60|recv=61|target=60|fpsOk=True|alive=True|lastFrameAge=7ms |at=22:18:39
[ 65186ms] idr 回归结束：最低 59/s、最高 62/s、不达标秒数 0、会话存活
```

### 3.2 ffmpeg 计数时间线（MENGYAN `E:\Agent\ffcount.ps1`，100ms 采样）

v1.1.9 回归窗口 `E:\Agent\ffcount19.log`：**782 样本**（22:17:21.684 → 22:18:48.299），计数分布 `0=194 / 1=588`，**MAX=1，count≥2 样本数 = 0**。
（0 出现在会话连接前与断开后的空窗，不是双管道。）

### 3.3 被控端日志（`E:\Agent\agent.log` 22:17~22:19，144 行）

- 异常扫描：`ERR|异常|Exception|双管道|FAIL|No process` → **0 命中**
- 关键帧/切档扫描：仅一条正常去重 `22:17:33.314 [OK] [切档] 帧率 60→60fps 预热式切换完成：参数未变…跳过重建（请求到切流 1ms）`
- 编码器启动正常：`22:17:06.532 / 22:17:15.408 / 22:17:33.139 H.265 hevc_nvenc · DXGI 输出 #0 @ 60fps 19660kbps`

### 3.4 构建门

- `dotnet build-server shutdown` → `dotnet build LanRemote.sln -c Release -m:1`：**0 警告 0 错误**
- `dotnet run --project tools\UnitTests -c Release`：**全部通过**（含 `RenderSizePolicy.FitInto` 六项契约）
- `dotnet build tools\CloseoutCheck -c Release -m:1`：0 错误

## 4. 部署（自更新链实测）

| 环节 | 记录 |
|---|---|
| 包 | `dist\AgentSingle9\LanRemote.Agent.exe`，67,825,074 B，SHA256 `8C1D5ABC864561BC04354698B1EE834838EDE6323D3592F591C922DA47A9FA60` |
| 传输 | LAN `_push\Serve-File.ps1`（端口 8921）→ MENGYAN `E:\Agent\_pull33.ps1`，sha256 双向核对一致 |
| 落地 | `E:\Agent\recv\LanRemote.Agent.exe`（22:16:55）→ 自更新 |
| 回执 | `update`：先报 `app=1.1.8` → InstallUpdate ok=True → **`被控端已回来：app=1.1.9 fps=60 屏数=1`** |
| 控制端包 | `dist\ClientSingle9\LanRemote.exe`，172,344,502 B，SHA256 `FF73F8151F117ECA9E454FAB3E1F7B10B5AA5ED8E92A8805866BFCE797401A49`（两端必须同为 1.1.9） |

## 5. 本轮未做（不要说成做了）

1. 10 档 churn 的**四联验收**（ffmpeg 时间线 max=1、每档收包 fps、每档渲染面比例、分辨率档生效模式回执）在 v1.1.9 上**尚未重跑**；1.1.6 的 `churn-10-v6-20261212.txt` 只能当"改前"基线（其 max=2）。
2. `3440×1440` 建屏这条路在 1.1.9 上**只做到"失败如实报 + 恢复原拓扑"**，还没有真机验证"建屏成功"（驱动侧无该放大档，预期仍会降级 → 但现在必须报 FAIL/降级原因，不再静默掉 GDI）。
3. 1:1 锐度 A/B 截图未取（LAN 禁 GUI，需用户侧或 MENGYAN 等价截图）。
