# R8（r7b）DTS/首帧/pts 碰撞/POC 残余归因与客户端观测补全（2026-12-13）

> 本轮只做客户端侧闭环；未部署被控端、未在本机起被控端、未连 8765 做真机会话（真机矩阵由主代理执行）。
> 证据基线：`docs/perf/matrix-res-054629.txt` 及 14 份 `matrix-res-*-054629.log`；上一轮 `matrix-res-044031.txt`；审计 `r6-fps-poc-dts-audit-20261213.md`、`r7-poc-burst-idr-20261213.md`。

## 闸门
- build Release `-m:1`：**0 错误 0 警告**。
- UnitTests：**PASS=298 FAIL=0**（与 R7 基线持平；本轮未新增纯策略，故无新增用例；既有 298 条无回归）。
- 约束遵守：未 git add/commit/push；Shared 未引入 Win32/Process/UI/Drawing/Net.Sockets；协议线格式未改、`ProtocolInfo.Version=1` 未动、`VersionStamp=1.1.11` 未变；未删用户文件/着色器缓存；收尾无遗留 LanRemote/ffmpeg 进程。

## 一、矩阵实测（054629，分辨率×{30,60} 组合）

| 场景 | fps | 解码/显示 fps | 重复pts | POC(stderr) | POC(统计行) | DTS | 重建 |
|---|---|---|---|---|---|---|---|
| native 2560×1600 | 30 | 26.8 / 26.8 | 0 | 74 | 30 | 0 | 0 |
| native 2560×1600 | 60 | 59.4 / 58.9 | 0 | 237 | 144 | 0 | 0 |
| client 3440×1440 | 30 | 29.4 / 29.4 | 1 | 7 | 6 | 0 | 0 |
| client 3440×1440 | 60 | 27.7 / 28.4 | 0 | 353 | 49 | 0 | 0 |
| custom 1920×1080 | 30 | 29.7 / 29.7 | 0 | 10 | 10 | 0 | 0 |
| custom 1920×1080 | 60 | 46.9 / 46.9 | 1 | 278 | 167 | 0 | 0 |
| custom 2560×1600 | 30 | 27.8 / 27.8 | 0 | 88 | 28 | 0 | 0 |
| custom 2560×1600 | 60 | 58.0 / 57.2 | 1 | 267 | 135 | 0 | 0 |
| custom 2560×1440 | 30 | 29.6 / 29.7 | 0 | 4 | 4 | 0 | 0 |
| custom 2560×1440 | 60 | 55.8 / 55.9 | 0 | 267 | 181 | 0 | 0 |
| custom 3440×1440 | 30 | 29.5 / 29.5 | 0 | 37 | 16 | 0 | 0 |
| custom 3440×1440 | 60 | 36.8 / 36.5 | 2 | 521 | 365 | 0 | 0 |
| custom 3840×2160 | 30 | 29.6 / 29.6 | 0 | 27 | 3 | 0 | 0 |
| custom 3840×2160 | 60 | 44.6 / 44.3 | 2 | 379 | 204 | **35** | 0 |

对照 R7 044031（60fps 单档）：native 56.4→59.4、1440 57.5→55.8、3440 40.2→36.8、3840 32.5→44.6；POC 总量同量级，3440/3840 仍为高位。乒乓、重建、迟到、在途 0 保持。

## 二、逐项归因

### 1. DTS 非单调（35 条，仅 3840×2160@60）

**已闭合**
- 分布：`matrix-res-custom-3840x2160-fps60-054629.log`，05:52:28.315 → 05:52:32.613，35 条；dts 306→476 步长 +5，全部为相等对（`306 >= 306`、`311 >= 311`…`476 >= 476`），无回退。其余 13 场景 DTS=0。
- 输入侧已排除：`PtsGuard`（Shared/Video/PtsGuard.cs:64-98）在入解码器前拦并列/回退 AU；裸管道喂 ffmpeg 不带 pts（H264Decoder.cs:140/371-406/430-465），ffmpeg 自行合成 dts。相等 dts 对不是客户端喂进去两条相同 pts 的 AU。
- 时序：DTS 簇落在 POC 突发与主动催 IDR 之后（21.771 / 23.977 / 28.388 / 29.993 / 31.596 五次 RefBurst 催帧），集中在 4K 高负载 + 重同步起播段。

**推断（未闭合）**
- 最可能为 ffmpeg 内部一入两吐/切片并行出帧错位：rawvideo 输出 muxer 收到两条共享同一合成 dts 的帧；裸管道无真实 pts 可对照，客户端在 .NET 侧看不到 ffmpeg 内部 dts。
- 输出侧 pts FIFO 配对（VideoPipeline.cs:271-291）：一入两吐时第二帧会弹走下一合法帧的 pts，弹到的 pts 仍为递增，输出侧 pts 单调守卫抓不到这种错位；且 `pts=0`（未对齐）帧不参与判定，硬加输出守卫有误伤合法帧的风险。

**阻塞前提（不在本轮硬改）**
- 根治需让 ffmpeg 拿到真实时间戳（容器化喂流或 wallclock 时间戳），属解码器输入链路大改；`frame` 线程档此前 A/B 反引入 DTS，已排除。解码线程模型本轮不动。
- rawvideo 告警对下游无害：本端不消费该 dts，画面呈现按 BGRA 帧序，不据此重建。

**本轮落地（仅观测）**
- 解码器新增 `DtsCount`（Interlocked long，stderr `non monotonically increasing dts` 计数，FlushInput 清零）；管线 `DtsSnapshot` 只读快照；主统计行新增 `DTS=<累计>`（H264Decoder.cs、VideoPipeline.cs、MainWindow.cs 统计行）。不触发重建、不改行为。

### 2. 虚拟屏 gdigrab 首帧 800ms 预算

**已闭合（客户端侧口径）**
- 800ms 预算在 Agent 侧：`AgentSession.cs:872-877`（800ms 内不足 3 帧即 `throw` "800ms 内没有出帧"），属被控端采集启动判定，不在客户端。
- 客户端侧首帧等待/退避口径：看门狗僵尸判据 = `Pushed>30 && Decoded==0 && 存活>1200ms`（VideoPipeline.cs:426-432）；解码器进程内依次试 3 档色度（H264Decoder.cs:111-119），失败由看门狗每 200ms 重试。客户端不存在 800ms 早退判据。
- 054629 唯一超阈值个案：2560×1600@30 首实例 `出首帧 4890ms / 首帧到达 3312ms`（pid 16444），无僵尸/失活日志，随后回落 nv12 1446×904（pid 29412）188ms 出帧、回 Live；客户端未误杀。

**deploy-blocked（Agent 侧，不上机）**
- 4K 首帧实测 200~700ms（AgentSession.cs:1194 注释），800ms 预算对 4K 偏紧；建议按像素量放宽首帧预算、失败退避重试或如实回滚不留半套状态。需新 Agent bundle 上机验证，本轮不部署。

### 3. 重复pts（3440@60 / 3840@60 各 2，client30/1080 60/1600 60 各 1）

**已闭合**
- 计数由 `PtsGuard` 并列（Duplicate）拒绝累加（VideoPipeline.cs:557），输入单调基线正常；稳态绝大多数场景为 0。

**推断（未闭合）**
- 同毫秒 pts 碰撞（`TickCount64` 毫秒分辨率下两个合法帧落在同一毫秒）与真重复 AU，当前口径无法区分。
- 要区分需在视频头尾部追加帧序号（seq）字段：属协议线改动，两端同步，`VideoPacketHeader` 现无 seq（Messages.cs:322-362）。客户端侧无编码器帧号可对照，本轮不埋点、不拆计数。

### 4. POC / 高分辨率解码不足

**已闭合（客户端侧已落地项，保持）**
- `MissingRefCount` 计数 + `RefBurstPolicy` 突发催 IDR（R7）在 3840@60 日志可见 5 次突发请求（21.771/23.977/28.388/29.993/31.596）；重建=0、迟到=0、在途=0。
- 参考帧保护队列改动风险大于收益，本轮维持跳过（R7b 复核：队列深 3，被挤最老帧通常不在 IDR 后保护顺位，改动需扩 5 处出队/回收路径，回归面 > 边际收益）。

**deploy-blocked（编码器/采集侧，旧端 μs 遥测为 0 无法核对）**
- 3440@60 36.8fps / POC521、3840@60 44.6fps / POC379、1080@60 46.9fps：主因疑在 NVENC 参考帧完整性、slices=4 与参考帧冲突、IDR 周期/AU 完整性、码控爬坡与 4K 采集吞吐。客户端统计行 POC/DTS 快照已就位，供新 bundle 上机后对照。

## 三、改动文件清单（本轮）
- `src/LanRemote.Client/Decoding/H264Decoder.cs`：`DtsCount` 计数（stderr 匹配 + FlushInput 清零 + 只读快照）
- `src/LanRemote.Client/VideoPipeline.cs`：`DtsSnapshot` 只读快照
- `src/LanRemote.Client/MainWindow.cs`：主统计行补 `DTS=<累计>`
- 客户端测试包 `_pkg/test-20261213/Client`：刷新 LanRemote.exe / LanRemote.dll / LanRemote.pdb / LanRemote.Shared.dll / LanRemote.Shared.pdb；**Agent 二进制未动**

未改：Shared 纯策略、协议头、解码器线程模型、Agent 源码、matrix-fps.ps1。

## 四、未闭合与阻塞清单

### 推断未闭合（客户端可继续观察，待真机复测）
- DTS equal-dts 对的确切 ffmpeg 内部成因（一入两吐 vs 切片错位 vs flush 重复帧），需输入 AU 数/输出帧数对账与带真实时间戳喂流对照。
- 重复pts 中同毫秒碰撞占比，待协议补帧序号后可拆分。

### deploy-blocked（等新 Agent bundle 上机，禁止自行 InstallUpdate）
- gdigrab 4K 首帧 800ms 预算放宽 / 退避重试 / 如实回滚；
- NVENC 参考帧完整性、slices 与参考帧冲突、IDR 周期与 AU 完整性、码控爬坡；
- 采集/编码 μs 遥测回传（现旧端恒 0）；
- Agent 自愈重建不重发 HelloAck、同模式短路等 R5/R7 已列项。

### 待主代理核对
- 暂存新包 `_pkg/A-r7/Agent/LanRemote.Agent.exe`：67,897,266 字节；实测 SHA256 `BE9B4E2939BB533CD92F934F6033AB0468B7B37217E3FEBA8C209AC71A299A05`，与任务给定值中段（`…B31C4053…` vs `…B37217E3…`）不一致，上传前需复核哈希；本轮仅 `--help` 级冒烟，未真机验证。

## 五、残留进程核对
- 收尾前 `Get-Process LanRemote,ffmpeg`：无遗留进程。
- 本轮未启动任何真机会话、未刷新 diag 归档；组合矩阵/帧率阶梯/虚拟屏专项真机复测由主代理协调执行。
