# R5 客户端↔被控端重建乒乓：防乒乓修复（2026-12-13）

## 闸门
- build Release `-m:1`：**0 错误 0 警告**。
- UnitTests：**PASS=288 FAIL=0**（上一轮基线 274 + 本轮新增 14 条 HandshakeSyncPolicy 用例）。
- 约束遵守：未 git add/commit/push；未在本机起被控端、未连 8765 做真机会话；Shared 未引入 Win32/Process/UI/Drawing/Net.Sockets；协议线格式未改、`ProtocolInfo.Version` 未动；同一时刻仅一个构建/测试。

## 证据复核（来自首矩阵与 3840 末次日志）
- `docs/perf/matrix-res-040401.txt`：7 场景首矩阵，native 2.1fps / client 34.2fps / 1080 13.7fps / 2560×1600 1.7fps（未建成）/ 2560×1440 14.9fps / 3440×1440 11.3fps / 3840×2160 10.6fps；1080/1440/3440/3840 均回执「已切到 … DISPLAY57，物理屏已关」。
- 末次 3840 日志（`_pkg\test-20261213\Client\LanRemote.log`）：04:07:00 起「收到二次 HelloAck」与「改分辨率回执」约每 570ms 交替、连续 16s+ 不收敛；解码器反复重建（2560×1600→3840×2160→1446×814 nv12），hevc 反复 `Could not find ref with POC`，关键帧请求累计 15 次。
- native 场景日志 04:04:25.798 与 04:04:27.693 种子指令连发两次，坐实「二次 HelloAck 重发种子」闭环。

## 根因与修复（方向 A/B/C，客户端侧）
1. **二次 Ack 被当首次握手**：`ClientSession` 收包循环里每条 HelloAck 都再次 `Invoke(HandshakeCompleted)`，与首次握手走同一个 `ApplyHandshake`，首/次 Ack 不分。
   - 新增 `ClientSession.HandshakeCompletedOnce`：首次 Invoke 后置位，二次补发读到 true。
2. **二次 Ack 误触发重建/重发/强制关键帧**（`MainWindow.ApplyHandshake`）：
   - 拓扑快照 `HandshakeKey`（屏数/原生宽高/编码/真彩）：未变则不清零尺寸基线、不 `ApplyVideoSize(force)` 重建解码器、不重复 `SendQuality(forceKeyframe:true)`；只回写能力位/设备名/缩放/清单等元数据。
   - 种子建屏/还原指令 `_seedDisplaySent` 一次会话只发一次；新建连接/重连复位。
   - `ApplyVideoSize` 的 `force` 只绕过 `_rescaleCount>500` 节流，**不再绕过尺寸同一性判断**：尺寸没变就不重建解码器（最后一道闸）。
3. 纯策略下沉到 `Shared/Video/HandshakeSyncPolicy.cs`：`TopologyChanged` / `ShouldSendSeededDisplay` / `ShouldSyncQuality`，可单测、无 UI/进程依赖。

## Agent 侧源码结论（方向 D，不部署、不起本机被控端）
触发链梳理：
- `AgentSession.RebuildPipelineLocked`（AgentSession.cs:1465）每次重建都 `SendHelloAck(Ok)`；调用方含：饿 IDR 受控重建（:1761）、无帧自愈重建（:1808）、几何检查重建（:1875/:1953）、切档重建（:2741）。客户端一旦把二次 Ack 当首握重发种子 DisplayMode，被控端 `ApplyDisplayMode` 停管+重建管线 → 再回 Ack，闭环成立。
- **已落地的安全改动**：
  - `ApplyDisplayMode`：虚拟屏已在位且读回宽高与请求完全一致、或已是物理原生时，走短路——不拆管、不重建管线，只刷新编码锁定/偏好并如实回执（防二次 Ack 重发指令造成管线乒乓）。
  - `VirtualScreen.ApplyActiveMode`：读回宽高已等于请求宽高时跳过重复 `ChangeDisplaySettingsEx`/拓扑再提交。
- **待真机 bundle 验证后再定（deploy-blocked，不在本轮部署）**：
  - gdigrab 虚拟屏 800ms 无帧判定：4K 首帧实测 1859ms，800ms 预算偏紧易误判；建议按像素量放宽首帧预算（对齐 IDR 等待预算口径），失败后退避重试或如实回滚，不留半套状态。
  - 自愈类重建（饿 IDR/无帧/几何）是否应避免重发 HelloAck：建议区分「拓扑真变」与「管线自愈」，自愈重建只刷新元数据、不触发客户端二次握手回填。
  - 旧端 DisplayMode 同模式重建、`CodecWatchdog` HEVC 4s 无包回退 H264 环路，需新 bundle 上机复核。

## runner 改造（方向 E）
`docs/perf/matrix-res.ps1` v2：
- 每场景先等「改分辨率回执 / 改分辨率未生效」出现（或 `ReceiptTimeoutSec=20s` 超时）再进稳态窗口；
- 主日志 + 最新一份会话 diag 日志按场景归档 `docs/perf/matrix-res-<场景>-HHmmss.log`（`-diag.log`）；
- 统计行全量记录：收包/解码/显示/在途/丢帧/迟到/重复pts/关键帧(请求/收到)/回执时刻/解码重建次数。

## 改动文件清单（本轮）
- `src/LanRemote.Shared/Video/HandshakeSyncPolicy.cs`（新增：拓扑/种子/质量同步纯策略 + 快照键）
- `src/LanRemote.Client/ClientSession.cs`（`HandshakeCompletedOnce` 标记）
- `src/LanRemote.Client/MainWindow.cs`（首/次 Ack 区分、种子一次会话、二次 Ack 不重建/不重复强制关键帧、force 不再绕过同一性判断）
- `src/LanRemote.Agent/AgentSession.cs`（同模式 DisplayMode 短路，不重复拆管/重建）
- `src/LanRemote.Agent/SystemTools/VirtualScreen.cs`（同模式跳过重复换模式）
- `tools/UnitTests/Program.cs`（14 条防乒乓用例）
- `docs/perf/matrix-res.ps1`（runner v2：等回执、分场景归档、全量统计）

## 矩阵复测（待真机，旧基线对照）
本轮未做真机复测（真机由主代理执行）。旧基线（matrix-res-040401.txt，首矩阵）：

| 场景 | 旧解码 fps | 旧关键帧(请求/收到) | 旧重建/备注 |
|---|---|---|---|
| native-follow-agent | 2.1 | 9/10 | 种子指令连发 2 次；POC 告警 |
| client-follow-local | 34.2 | 2/22 | POC 告警 |
| custom-1920x1080 | 13.7 | 25/30 | 回执 DISPLAY57 |
| custom-2560x1600 | 1.7 | 9/10 | 未建成；种子重发 |
| custom-2560x1440 | 14.9 | 14/20 | 回执 DISPLAY57 |
| custom-3440x1440 | 11.3 | 22/27 | 回执 DISPLAY57 |
| custom-3840x2160 | 10.6 | 15/20 | 乒乓 16s+，解码器反复重建 |

复测关注点：二次 Ack 日志应出现「二次 Ack 拓扑未变：跳过尺寸基线清零与解码器重建」；种子指令每场景仅 1 次；关键帧请求数显著回落；3840 场景不再出现 570ms 级 Ack/回执交替与解码器反复重建。复测结果落 `docs/perf/matrix-res-<时间戳>.txt`。

## 未闭合项 / 部署阻塞清单
- **本轮不部署 Agent 二进制**；以下改动随新 Agent bundle 上机，部署前由主代理裁决：
  1. 备份：现网 `LanRemote.Agent.exe/.dll/.runtimeconfig.json/.deps.json`（MENGYAN `192.168.31.8`）整目录留存；记录现网 SHA256。
  2. 新 bundle：记录待部署 exe/dll 的 SHA256、版本/BuildTicksUtc；部署清单标注「同模式短路、ApplyActiveMode 跳重复换模式」两项来源。
  3. 回滚：保留旧目录快照，异常时整体还原并校验 SHA256；不做原地覆盖。
  4. 待验结论：gdigrab 首帧预算按像素量放宽 + 退避重试；自愈重建不重发 HelloAck；HEVC 回退环路与旧端同模式重建复核。
- 历史挂起项不变：SPS 实测到达帧尺寸无协议回传；FileXfer.ParseListResult 嵌套形态；StatsMessage/ControlAckMessage 无 Remaining 兜底；采集/编码 0μs 路径；码率自适应；S5a 排队环；chroma 三档振荡；125%/200% 注入落点；重建节流 D5；ack 协议追加帧率摘要 D6；快照 Hz 陈旧；旧端 2 字节 Hz 口径待正式 bundle 定论。
