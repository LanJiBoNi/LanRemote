# R9 新端真机现状与待办（2026-12-13）

> 基线：Release 构建 0 错 0 警；UnitTests 全部通过（298 条无回归）。新 Agent bundle 已从当前工作树重新发布并部署到 MENGYAN（192.168.31.8:8765，token LAN2026），旧端未回滚，握手/视频/音频在线。

## 一、真机基线（probe）

- Status=Ok，Host=MENGYAN，**Codec=H265**（auto 且 hevc_nvenc 可用，优先 HEVC），AppVersion=1.1.11，ProtocolInfo.Version=1，VersionStamp=1.1.11。
- DeviceId=46c7f6bd-f279-49dc-84ef-64bddd38ddf3；Caps 含 FileTransfer/RemoteQuit/MonitorPower/AudioMute/Gamepad/OutputScaling/SelfDrawnCursor/SelfUpdate/TrueColor444/Hevc/NormalizedMouse/Audio。
- Monitor 2560×1600 @(0,0) 60Hz，Scale=200 Dpi=192，\\.\DISPLAY1。
- 远端安装/接收：`E:\Agent`、`E:\Agent\recv`；服务名 LanRemoteAgent；ffmpeg.exe 旁置；旧包备份 `E:\Agent\LanRemote.Agent.exe.bak`（67,881,394 B）。
- 新包 SHA256 `C18DB533990CC10F4A5A00543025FEC6D8C30338833D23999325493589D02FF6`（67,897,266 B，dist\AgentDeploy\）。
- 时钟偏移告警 -99404781ms 为表象：两端 TickCount64=开机毫秒、uptime 不同，打点时相加抵消，非 bug。
- agent.log 被服务独占，FileServe 下载会报占用；会话档案 `E:\Agent\diag\<ts>-session.log` 可取。TestSuite 已加 `--get=<远端路径> [--out=<本地>]` / `--list=<目录>`。

## 二、60fps 分辨率矩阵（matrix-res-133344.txt，native/client/custom × 60）

| 场景 | 编码/原生 | 解码fps | 显示fps | 重建 | 迟到 | 丢帧 | 重复pts | POC | DTS |
|---|---|---|---|---|---|---|---|---|---|
| native-follow-agent | 2560×1600 | 44.7 | 44.4 | 0 | 0 | 0 | 0 | 68 | 0 |
| client-follow-local | 3440×1440 | 54.6 | 54.7 | 0 | 0 | 0 | 1 | 229 | 0 |
| custom-1920×1080 | 1920×1080 | 57.2 | 56.3 | 0 | 0 | 0 | 0 | 46 | 0 |
| custom-2560×1600 | 2560×1600 | 57.3 | 57.2 | 0 | 0 | 0 | 0 | 46 | 0 |
| custom-2560×1440 | 2560×1440 | 58.5 | 57.8 | 0 | 0 | 0 | 0 | 221 | 0 |
| custom-3440×1440 | 3440×1440 | 57.9 | 57.6 | 0 | 0 | 0 | 0 | 165 | 0 |
| custom-3840×2160 | 3840×2160 | 51.9 | 52.0 | 0 | 0 | 0 | 0 | 119 | 0 |

- DTS 全 0（R7b 旧端 4K60 的 35 条 equal-dts 未复现）；重建/迟到/挤队/在途全 0。
- 采集/编码 μs 遥测仍恒 0（ffmpeg 进程内抓屏编码，.NET 取不到）。

## 三、POC 缺引用定位（ab-decthread-134215）

解码线程模型 A/B（native 2560×1600@60，LR_DECTHREAD=slice/single/frame）：

| 线程模型 | POC(stderr) | 解码fps | 显示fps |
|---|---|---|---|
| slice（默认） | 118 | 54.1 | 53.8 |
| single | 176 | 56.7 | 56.4 |
| frame | 135 | 53.5 | 53.4 |

**结论：解码器线程模型不是根因**（单线程仍缺引用）。客户端队列在途 0、丢帧 0、迟到 0，网络分帧/加密/重组经核对无丢包。

- POC 时序（slice）：24s:2 → 26s:10 → 27s:14 → 28s:16 → 29s:10 → 30s:21 → 31s:24 → 32s:14 → 33s:4 → 34s:1 → 35s:2。解码器 #1 20.868 起、**出首帧 5094ms（超 3s 预算）**；#2 26.010 因 chroma 回退重建、出首帧 1781ms；POC 集中在两次重建后的 ~9s 恢复尾段，随后回落。
- 两次解码器重建：#1 chroma=none 2560×1600 → #2 nv12 1446×904（色度候选回退重试）。
- 待查编码器侧候选（历史 R6/R7b 未闭合）：NVENC 参考帧完整性、`-slices 4` 与参考帧冲突、IDR 周期/AU 完整性、码控爬坡、HEVC 本身在该 GPU/ffmpeg n7.0 的表现。可在编码器侧做 slices=1、H264 vs HEVC 对照（需改 agent 参数并重新发布部署）。
- 已知潜在协议瑕疵（非当前症状主因，暂不动）：`VideoPayload.WriteH264Header` 第 0 字节 codec 恒写 H264=1，HEVC 也写 H264；客户端 `ClientSession:307`、`VideoPipeline:508` 按 H264 判分支。若要修，必须同时：消息头写真 codec、客户端两处改为 `is H264 or H265`，并客户端/被控端一起发，避免灰度错配。

## 四、TestSuite 12 项失败甄别（newagent-fullsuite-1327.txt）

### 套件 harness 错配（非产品缺陷，应改工装断言）
- **T06/T09/T10 SPS 解析失败**：端侧协商 **H265**，`tools\TestSuite\SpsParser.cs` 只解析 H264 Annex-B（NAL type 7）。要么补 HEVC SPS 解析，要么从 ack/编码尺寸取分辨率校验。关键帧 16384 B 截断是 RawClient 上限，需一并核对。
- **T12 静音读回"状态没变化"**：AudioProbe 读的是本机 LAN 音量，静音作用在远端 MENGYAN；应读远端状态（或改断言口径）。
- **T14 列用户目录为空**：套件传本机 `SpecialFolder` 路径让远端列，远端无此路径；应传远端存在目录。
- **T15/T16/T17/T18 文件通道**：T15 校验的是本地接收目录（`C:\Users\Lan\Downloads\LanRemote`）是否新增，文件实际落远端；T17 下载依赖 T15 前置产物连带失败。本轮部署上传（FileHelper.Upload）已证明通道本身可用。工装应：上传后让远端 list/回读校验，下载用远端真实路径。

### 待真机复核的产品项
- **T08 升帧 90 实测 71.6、T22 20s 均值 67.9**：物理屏 60Hz 采集上限；ddagrab/gdigrab 超 60 档靠补帧输出。需核对高帧率档是否被错误钳制、补帧节奏是否如实上报，区分"物理天花板"与"软件降帧"。
- **T23 息屏后 0fps**：可能是 MonitorOff 后 DXGI 停发、GDI 兜底重建窗口内被采样到 0fps；也可能 GDI 兜底未出帧。需复现并核对息屏→GDI 回退时序与日志。

## 五、硬规则（不得违反）

- 被控端只能 MENGYAN 192.168.31.8:8765；**严禁 LAN 本机起被控端自测**。主动 TCP 连 8765 会顶掉真人会话；健康检查只 LISTEN 不建连。
- 同一时刻只跑 1 个构建/1 个测试，不起并行 ffmpeg。
- Shared 保持无 Win32/Process/UI/Drawing/Net.Sockets；协议号段/能力位只追加不改旧结构。
- 不删用户文件；不杀在跑进程（自启测试实例除外）；不删着色器缓存。
- 工作树脏，**禁 git add/commit/push**。发布命令：`dotnet publish src\LanRemote.Agent\LanRemote.Agent.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=false -o dist\AgentDeploy`。
- 改完必须过闸门：Release 构建 0/0 + UnitTests 全绿；客户端包刷新 `_pkg\test-20261213\Client`；矩阵/组合回归 ≥3 次。
- ps1 用 `pwsh -File`（5.1 读无 BOM UTF-8 中文会解析失败）。
