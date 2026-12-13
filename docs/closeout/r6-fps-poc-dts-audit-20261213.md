# R6 帧率 / POC / DTS 残余问题只读审计（2026-12-13）

> 本轮只做只读代码审计与归因，**未跑构建、未跑真机、未部署被控端**；客户端安全补丁均为候选，待主代理放行后再落码过闸。
> 证据基线：`docs/perf/matrix-res-042239.txt` + 归档分日志 `matrix-res-*-042239.log`；`docs/perf/matrix-fps-042737.txt`；旧基线 `matrix-res-040401.txt` / `matrix-fps-034704.txt`。

## 0. 总览（已闭合）
- **乒乓已消除**：7 个分辨率场景解码重建次数=0、全部 Live、丢帧 0+0、迟到 0（`matrix-res-042239.txt` 各行）。
- 解码 fps 对比旧基线全面回升：native 2.1→57.6、client 34.2→59.1、1080 13.7→51.0、2560×1600 1.7→58.8、1440 14.9→58.4、3440 11.3→42.0、3840 10.6→52.8。
- 残余三类：HEVC `Could not find ref with POC`（各场景 109~404，3440 最重）；90 档 `non monotonically increasing dts`；高帧率（60/90/120/144）解码帧率上不去。
- 帧率矩阵对照（旧→新，收包/解码/显示，丢帧）：

| 目标fps | 旧收包/解码/显示 | 新收包/解码/显示 | 新丢帧(挤/等) | 备注 |
|---|---|---|---|---|
| 30 | 30 / 29.7 / 29.5 | 30 / 29.7 / 29.9 | 0+0 | 达标 |
| 45 | 45 / 44.6 / 44.6 | 43 / 35.0 / 35.9 | 0+22 | 等关键帧丢 22 |
| 60 | 60 / 60.1 / 59.8 | 59 / 47.6 / 47.7 | 0+0 | 解码侧掉帧 |
| 90 | 60 / 59.4 / 58.4 | 71 / 55.0 / 55.0 | 0+0 | 伴 2 条 DTS 告警 |
| 120 | 60 / 59.5 / 58.9 | 60 / 53.5 / 53.6 | 0+0 | 解码侧掉帧 |
| 144 | 136 / 99.6 / 99.1 | 61 / 51.9 / 51.5 | 0+0 | 收包先腰斩（旧端采集/编码侧） |

---

## Q1. PtsGuard 是否过拒

### 接线与口径（已闭合）
- 接线点：`src/LanRemote.Client/VideoPipeline.cs:551` `PtsGuard.Check(_lastAcceptedPts, header.PtsMs, header.Keyframe)`；拒绝则 `_droppedDupPts++` 并 `return`（:552-556），接受后 `_lastAcceptedPts = ptsDec.Baseline`（:557），pts 入队 :561。
- pts 来源：编码器侧 `src/LanRemote.Agent/Encoding/H264Encoder.cs:1380-1383`，对齐时钟下 `pts = unchecked((uint)(Environment.TickCount64 + offset))`，未对齐写 0；客户端解析 `Shared/Messages.cs:339`（U32）。
- 判定顺序（`Shared/Video/PtsGuard.cs:64-98`）：pts=0 未对齐放行且基线不动 → 首样本立基线 → IDR 重置基线 → 并列拒 Duplicate → 回退拒 Backward → 递增 Ok。
- 清基线点：Stop/ClearPendingPts/QueueFlushed/重同步（VideoPipeline.cs:545、597、606、300、336、363、432）。

### 是否把合法帧误判拒绝
- **未发现把合法递增帧误拒的证据（已闭合）**：稳态 `重复pts` 样本值为 0（diag 会话日志稳态段 `重复pts=0`）；被挡的并列/回退集中在开场突发（`20261213-042934-session.log`：开场两样本 `重复pts=11`、`重复pts=9`，之后归 0）。
- **推断（未闭合）**：pts 用 `TickCount64`（毫秒分辨率），两个合法访问单元若在同一毫秒内 finalized，会得到**相同 pts**，被当 Duplicate 拒绝——这属于"同毫秒碰撞"，当前规则无法区分"真重复 AU"与"同毫秒两帧"。高帧率/开场突发下可能误丢一帧。日志里无法反推被拒帧是真重复还是碰撞，需补埋点区分。
- **推断（未闭合）**：守卫只容忍单调递增，不做网络重排序缓冲；若 TCP 之上出现少量乱序（应用层队列），后到的稍旧帧会被 Backward 拒。当前 TCP 可靠有序，证据上未见乱序丢帧主线。
- 编码器 `bf=0 -delay 0 -zerolatency 1`（H264Encoder.cs:905/917），无 B 帧，解码序=显示序，正常流序应单调；守卫规则与该编码口径一致。

### 统计口径缺口（已闭合，需补）
- `重复pts` 只在 `[显示]` 诊断样本（`MainWindow.cs:2521` 取 `TakeDroppedDupPts()`、:2542 落行），**`画面统计` 主统计行（:5456-5462）没有重复pts 字段**；且 `TakeDroppedDupPts` 是取出即清零（VideoPipeline.cs:126），200ms 采样间隔外的累计值会丢。runner 从主日志取不到重复pts，只能回退 diag 样本。
- 现有纯策略用例归类（`tools/UnitTests/Program.cs:1237-1267`）已覆盖：未对齐放行基线不动、首样本立基线、正常递增推进、并列 Duplicate、回退 Backward、IDR 并列/回退重置、IDR 后再并列拒绝。**无缺失反例类目**；候选补充：同毫秒并列（当前归 Duplicate，标注为"碰撞不可区分"）、未对齐样本夹在两条已对齐样本之间基线不动。

## Q2. 残余 DTS 非单调（761>=761 / 766>=766）

### 链路事实（已闭合）
- 解码器输入是裸 Annex-B 管道：`-f hevc/h264 -i pipe:0`（`Decoding/H264Decoder.cs:140`）；`Push`（:371-406）只排队 AU 字节，`WriteLoop`（:430-465）只 `stdin.Write` 裸码流，**pts/keyframe 不进 ffmpeg**，ffmpeg 自行合成输入时间戳。
- 输出 `-fps_mode passthrough -f rawvideo -pix_fmt bgra pipe:1`（:144）；输出侧 ReadLoop（:291-339）按固定 BGRA 帧长读帧，**不带 pts、无输出去重**。
- 告警来源：rawvideo 输出 muxer 收到 dts 未递增的帧。输入侧 PtsGuard 已拦并列/回退 AU，所以 equal-dts 配对**不是**客户端喂进去两条相同 pts 的 AU（已闭合排除该路径）。

### 归因（推断，未闭合）
- 最可能：**ffmpeg 内部一入两吐 / 切片并行出帧错位**。`-threads 4 -thread_type slice`（:139）切片并行下，某帧在解码器内被复制或补帧，或 flush/起播段重复输出，导致两条输出帧映射到同一合成 dts。裸管道无真实 pts 可对照，客户端在 .NET 侧看不到 ffmpeg 内部 dts。
- 次要可能：起播/GOP 中段 + 丢参考帧后解码器用旧帧顶替，输出次序回叠；与 Q3 同源。
- 证据：90 档两条告警 `761 >= 761`、`766 >= 766`（matrix-fps-042737.txt:24、27），数值相等（非回退），符合"重复输出一帧"而非"帧序倒退"；144 旧基线同类告警 `824>=824 / 825>=825 / 826>=826`（matrix-fps-034704.txt:38-41）。

### 客户端安全修复候选（待放行，未实现）
1. 输出侧二次兜底：解码器回调按 `_ptsQueue` FIFO 配对，若连续两帧弹出的 pts 相同或回退，丢弃后一帧（队列缺项时记日志）；不协议、不动线格式。
2. 解码线程模型 A/B：`thread_type slice` 对照 `frame` / `-threads 1`，真机比 POC 计数与 DTS 告警（见 Q3）。
3. 根治需让 ffmpeg 拿到真实时间戳（容器化输入或 wallclock 时间戳），属解码器参数大改，单列评估。

## Q3. POC `Could not find ref with POC` 归因

### 链路事实（已闭合）
- 重组：`Shared/Protocol.cs:261-277` 长度前缀 + `ReadExact` 整包重组；TCP 可靠有序，传输层不丢、不乱序、不重复。
- 客户端入队：`ClientSession.EnqueueVideo`（:300-361）：非关键帧迟到 >150ms 丢（:314-325）；resync 期非 IDR 丢（:332-341）；队列满 `MaxQueuedVideo=3`（:90）丢最老帧（:343-355）。
- 送解码：`VideoPipeline` 过 PtsGuard 后进 `_decoder.Push`（:574）。
- 编码器：`-g {gop} -bf 0 -delay 0 -zerolatency 1 -slices 4`（H264Encoder.cs:905/917），GOP 1s（:380）；HEVC/NVENC 路径。
- 解码参数：`-flags low_delay -threads 4 -thread_type slice`（H264Decoder.cs:135-139）。

### 三类根因与证据占比（推断，需真机 A/B 定量）

| 根因类 | 证据 | 权重判断 | 可在哪侧改 |
|---|---|---|---|
| A. 起播/GOP 中段缺参考帧 | POC 集中在首帧前后，POC 值 1/3/5…循环随 IDR 重置；开场突发丢帧 `开场补发突发 13 帧`（3440 日志 04:25:00.381）、`19 帧`（client 日志 04:23:09.029） | 开场段必然出现，不可避免；稳态 POC 不归此类 | 客户端：起播等首个 IDR 再解（现有 resync 路径） |
| B. 客户端队列丢参考帧 | 队列仅 3 帧，解码器一卡就挤掉最老 P 帧；45 档丢帧 0+22；稳态 POC 仍持续（3440 第三实例 12s 内 383 条） | 稳态 POC 的主要客户端侧贡献 | 客户端：参考帧保护 / 队列水位 / 丢帧后主动催 IDR |
| C. 编码器/码流侧（NVENC slices、参考帧完整性、IDR 周期、码控爬坡） | 旧端采集/编码 μs 遥测为 0（deploy-blocked，无法核对）；`missing picture in access unit with size 12`（3440 日志 04:25:00.408）；144 收包先腰斩到 61/s | 高帧率掉帧与部分稳态 POC 疑与此相关 | 必须被控端新 bundle 部署后复核 |
| D. 解码切片并行/低延迟线程模型 | slice 并行 + low_delay 是否修剪参考帧，缺对照实验 | 次要待证 | 客户端可 A/B 线程模型 |

### 证据细节
- 3440 场景三个解码器实例：2560×1600（pid 42640）→ 3440×1440（pid 29684）→ nv12 1448×606 回退实例（pid 37768）；POC 按实例 21 / 383，告警持续到 04:25:14.628，非纯开场。
- POC 计数（res 归档日志，按 stderr 行数；不含 "Last message repeated N times" 展开）：native 158、client 156、1080 178、2560×1600 109、1440 230、3440 404、3840 126。
- 编码器 slices=4 与参考帧列表：标准 NVENC 空间切片不破坏帧间参考关系；是否与客户端 slice 解码并行冲突，需 A/B 验证，当前不判冲突。

### 客户端可做缓解（候选，待放行）
1. 解码线程模型 A/B：`-thread_type slice` ↔ `frame` ↔ `-threads 1`，对照 POC/DTS/出帧时延。
2. 缺参考帧保护：连续 POC 计数超阈值时主动 `RequestKeyframe`（现有 NeedKeyframe/看门狗通道），缩短花屏窗口。
3. 队列参考帧保护：IDR 不可丢已有；评估 P 参考帧在 3 帧水位下的取舍，避免挤掉紧接 IDR 后的参考帧。

### 必须被控端部署才能改（deploy-blocked）
- NVENC 参考帧完整性 / slices 与参考帧冲突；IDR 周期与应急 GOP 落地；码控爬坡与高帧率采集能力（144 收包腰斩源头）；AU 不分片、header-only AU 漏网（`size 12 missing picture`）；采集/编码 μs 遥测回传。

## Q4. runner 口径复核与补全

### matrix-res.ps1 现状复核
- 已闭合：等回执/超时再进稳态（:60-79）；主日志归档（:105）；POC/DTS 计数合并主日志+diag（:99-100）；重建次数合并两端（:91）。
- **缺陷 1（已闭合）**：`[显示]` 样本只写 diag 会话日志，主日志没有；但 :86 `$show` 从 `$main` 取，导致 `关键帧/重复pts` 回退到主统计行，而主统计行无重复pts → `重复pts` 恒为 `-`。应改为从 `$diag` 取 `$show`。
- **缺陷 2（已闭合）**：diag 归档本轮未产出（perf 目录无 `-diag.log`），需核对 `Get-LatestDiagLog` 与拷贝时机（运行中文件 `FileShare.ReadWrite` 是否可读、拷贝是否被静默吞掉；`$ErrorActionPreference='Continue'` 会盖异常）。
- **缺陷 3（已闭合）**：POC/DTS 只数告警行，未展开 `Last message repeated N times`；口径应标注"告警行数（未含 repeated 展开）"，或在脚本里把 repeated 次数累加。
- **缺陷 4（已闭合）**：重建次数 diag 走 `● 解码重建` Cut 行，主日志无此行；当前合并两端是对的，但 summary 标签应注明来源含 diag。

### matrix-fps.ps1 待补（候选，未实现）
- 仿 res.ps1：每场景清主日志+diag、独立归档 `matrix-fps-<fps>-HHmmss.log`；summary 行补 关键帧(请求/收到)、重复pts、丢帧(挤/等)、迟到、POC 计数、DTS 计数、重建次数；`[显示]` 从 diag 取。

### 附带发现：`--mode=client` 别名未识别（已闭合归因）
- client 场景日志首行：`命令行 --mode=client 无法识别（可选 native/client/custom），忽略`（matrix-res-client-follow-local-042239.log:2）。
- 原因：`ApplyCliSeed`（MainWindow.cs:1958）用 `Enum.TryParse("client", ...)`，枚举名是 `ClientScreen`（:48），别名 `client` 解析失败 → 种子被忽略、回退 Native、未发 DisplayMode、故无回执。**不是协议设计问题，是别名映射缺失**。
- 候选修复：`ApplyCliSeed` 显式映射 `native→Native、client→ClientScreen、custom→Custom`（不动枚举名与协议）。

## 补丁候选清单（均未实现、未过闸，待主代理放行）
1. `MainWindow.ApplyCliSeed`：补 `client→ClientScreen` 别名（修 client 场景种子失效/无回执）。
2. 主统计行补 `重复pts` 字段，或提供非清零快照 getter，让 runner/主日志可观测守卫丢弃量。
3. 解码输出侧 pts 二次兜底去重（同值/回退丢弃后一帧）。
4. 解码线程模型 A/B 参数对照项（slice/frame/单线程）。
5. POC 阈值触发主动催 IDR。
6. runner：fps 脚本归档+计数；res 脚本 `$show` 改从 diag 取；diag 拷贝时机与 repeated 计数口径。

## 未闭合项
- 稳态 POC 与高帧率掉帧的定量归因（客户端队列 vs 编码器侧）需真机 A/B 拆分；旧端遥测 μs=0 无法核对采集/编码耗时。
- DTS equal-dts 是否为 ffmpeg 一入两吐，需输出侧帧计数与输入 AU 计数对账后定性。
- 历史挂起项不变：SPS 实测尺寸无协议回传、FileXfer 嵌套、Stats/ControlAck Remaining 兜底、0μs 路径、码率自适应、S5a 排队环、chroma 振荡、注入落点、D5 节流、D6 ack 帧率摘要、Hz 陈旧、旧端 Hz 口径。

## 部署阻塞
- 本轮未部署任何 Agent 二进制；Q3-C 编码器侧项与 gdigrab 首帧预算/退避重试、自愈重建不重发 Ack 等，随新 bundle 上机，部署清单（备份/SHA256/回滚）另列，交主代理裁决。
