# R2 握手侧核查取证：Hello → HelloAck 链路是否被显示状态扰动（2026-12-13）

- 核查对象：被控端（Agent）侧，`src/LanRemote.Agent/`，分支 `feat/p0abc-p1de-heal-20261212`。
- 核查方式：只读代码 + 只读 git 历史/反编译快照比对；**未改任何源码，未执行 git add/commit/push，未连真机、未部署、未杀进程**。
- 背景命题：新控制端连旧被控端，握手崩在 HelloAck 解析（记录字段错位）。用户假设：「是不是刚开始控屏就直接对屏幕出手（改分辨率/虚拟屏/DPI/采集模式）扰动了 Ack 或会话状态？」
- 证据分级：【事实】= 代码/快照可直接核对；【推断】= 由代码机制推出，无现场二进制直接证据；【未知】= 现有材料无法定性。

---

## 0. 核心结论

**用户假设「不成立」。**

- 【事实】从 Agent 收到 Hello 报文到 `HelloAck` 落线发送，整条握手方法（`PerformHandshake`）内**没有任何**分辨率/显示模式写入、虚拟屏挂载摘挂、DPI/缩放改写、采集模式切换、编码器重建或屏幕录制设备打开的调用。Ack 报文在 `SendRawAck` 里由内存字段直接序列化（`AgentSession.cs:649-674`），其前面没有显示状态写操作能改动 Ack 载荷或会话几何。
- 【事实】所有真正的显示写动作（虚拟屏挂载/摘挂、`ChangeDisplaySettingsEx`、`SetDisplayConfig`、息屏点亮、原生分辨率快照后恢复偏好档）都排在 **Ack 发出之后**，在 `PerformHandshake()` 返回、`_running=true` 之后才执行（`AgentSession.cs:203` 返回 → `240/269/292/308/329/345` 依次）。
- 【推断】现场「记录字段错位」属于**纯协议线格式问题**：两端二进制对 `MonitorInfo` 记录前缀 / Ack 尾部字段的排版不一致；不是握手期间被控端改了屏幕、把 Ack 或会话状态带偏。
- 【未知】现场到底是哪一份被控端二进制、哪一版排版在错位；本次核查捕获的反编译快照里，记录前缀始终未把 Hz 插进记录中间（见 §5）。

---

## 1. Hello → Ack 全链路（按执行顺序，file:line）

### 1.1 连接入口（会话线程建立）

| 序 | 步骤 | 位置 | 说明 |
|---|---|---|---|
| E1 | TCP 接受连接 | `src/LanRemote.Agent/AgentServer.cs:66` `AcceptTcpClient()` | 监听线程取到新连接 |
| E2 | `allowStart` 恒为 true | `AgentServer.cs:79` `bool allowStart = true;` | `_allowStart` 注入会话；Busy 门控在当前调度路径上实际恒放行 |
| E3 | 构造会话 | `AgentServer.cs:97` `new AgentSession(client, _options, _ffmpegPath, allowStart)` | 仅存字段，无显示动作 |
| E4 | 会话线程启动 | `AgentServer.cs:100-120` → `session.Run()` | 新线程跑 `AgentSession.Run` |
| E5 | 租约计数 +1 | `src/LanRemote.Agent/AgentSession.cs:190` `DisplaySessionState.Acquire()` | 【事实】仅内存计数器自增（`DisplaySessionState.cs:24-32`），不调任何显示 API |
| E6 | 进入握手 | `AgentSession.cs:203` `if (!PerformHandshake()) return;` | **Ack 边界：以下全部在 Ack 发出前** |

### 1.2 `PerformHandshake()` 内部（`AgentSession.cs:488-587`）

| 序 | 步骤 | 位置 | 触碰显示状态？ |
|---|---|---|---|
| H1 | 枚举显示器到 `_monitors` | `AgentSession.cs:490` `_monitors = Monitors.Enumerate();` | 只读枚举，见 §3、§4 |
| H2 | 建帧连接（未加密） | `AgentSession.cs:493` `new FramedConnection(stream, null, leaveOpen: true)` | 【事实】仅流 + 可选 AES（`Protocol.cs:201-211`），无显示副作用 |
| H3 | 发 Challenge | `AgentSession.cs:495` `TryWrite(MessageType.Challenge, challenge.Serialize())` | 密码学/网络 IO |
| H4 | 等待并读 Hello | `AgentSession.cs:501` `raw.TryRead(buffer)` | 网络 IO |
| H5 | 报文类型校验 | `AgentSession.cs:512-516` `buffer.Type != MessageType.Hello` | 纯判断 |
| H6 | Hello 解析 | `AgentSession.cs:518-527` `HelloMessage.Parse(buffer.Span)` | 【事实】纯二进制解析（`Messages.cs:132-147`）；解析失败直接返回，不发 Ack |
| H7 | 协议版本比对 | `AgentSession.cs:529-533` `hello.Version != ProtocolInfo.Version` → `SendRawAck(VersionMismatch, …)` | 常量 `ProtocolInfo.Version = 1`（`Protocol.cs:16`）；比对失败分支只发 Ack |
| H8 | 连接码校验 | `AgentSession.cs:535-542` `Auth.DeriveKey` / `ComputeResponse` / `FixedEquals`；失败 `SendRawAck(BadToken, …)` | 【事实】PBKDF2/HMAC-SHA256 恒定时间比较（`Protocol.cs:534-572`），无显示动作 |
| H9 | 应用版本告警（不拦截） | `AgentSession.cs:546-550` `VersionStamp.Same(hello.AppVersion, …)` | 纯字符串比较（`VersionStamp.cs:54-60`），只打日志 |
| H10 | 落会话选择参数 | `AgentSession.cs:552` `_monitorIndex = Clamp(hello.MonitorIndex, …)` | 仅索引 int 字段 |
| H11 | 帧率/剪贴板参数 | `AgentSession.cs:553-558` `clientFps` / `_maxFps = Clamp(...,5,240)` / `_clipboardEnabled` | 仅内存 int/bool；**尚未存在采集后端**，不切采集模式 |
| H12 | 时钟对齐 | `AgentSession.cs:562-567` `_clockOffsetMs` / `_clockAligned` | 纯时间戳换算 |
| H13 | Busy 门控 | `AgentSession.cs:569-573` `if (!_allowStart) SendRawAck(Busy, …)` | 失败分支只发 Ack；当前路径 `_allowStart=true` |
| H14 | 规划编解码 | `AgentSession.cs:576` `var planned = PlanCodec();` | 【事实】只返回 `VideoCodec` 枚举（`AgentSession.cs:589-605`）；`HevcAvailable()` 可能 spawn `ffmpeg -encoders`（`Ffmpeg.cs:24-39`，`AgentSession.cs:608-624`），不碰显示 |
| H15 | 组装并发送 HelloAck | `AgentSession.cs:577` `SendRawAck(raw, HelloStatus.Ok, string.Empty, planned)` | 见 §1.3；**Ack 落线在此** |
| H16 | 握手结束后建加密连接 | `AgentSession.cs:580` `_conn = new FramedConnection(stream, …)` | 已在 Ack 之后 |

### 1.3 `SendRawAck` 组装（`AgentSession.cs:649-675`）

| 序 | 字段/调用 | 位置 | 性质 |
|---|---|---|---|
| A1 | 找控制端更新包 | `AgentSession.cs:651` `ClientPackage.Find(_options)`；`:667` `ClientPackage.SizeOf(package)` | 【事实】文件系统扫描/`FileInfo.Length`（`ClientPackage.cs:22-47`），无显示动作 |
| A2 | Ack 字段赋值 | `AgentSession.cs:652-672` | 状态/加密位/主机名/Codec/ActiveMonitor/Fps/`Monitors=_monitors`/Message/Capabilities/DeviceId/BuildTicksUtc/AppVersion/包路径/包大小 |
| A3 | 能力位组装 | `AgentSession.cs:662` → `Capabilities()`（`:626-647`） | 内部：`HevcAvailable()`（ffmpeg `-encoders` 探测）；`H264Encoder.HardwareSupportsTrueColor`（`H264Encoder.cs:106-129`）——【事实】用 lavfi 黑帧 `color=black:s=320x240` 走一遍编码器探测（`:142-147`），**不打开屏幕录制设备、不重建在线编码器** |
| A4 | 设备身份 | `AgentSession.cs:663` `DeviceIdentity.Get()` | 【事实】本地 `device.id` 文件读写（`Discovery.cs:205-233`），无显示动作 |
| A5 | 生成时间戳 | `AgentSession.cs:664` `BuildStamp.TicksUtc` | 【事实】`File.GetLastWriteTimeUtc`（`BuildStamp.cs:10-19`），只读文件元数据 |
| A6 | 被控端缩放上报 | `AgentSession.cs:669` `ScalePercent = DpiReading.PercentOf(name)` | 【事实】只读：`GetDpiForMonitor` / `GetScaleFactorForMonitor` / 注册表只读（`DpiReading.cs:102-147, 163-173`，注册表 `writable:false` `:243,247`）；内部会再枚举一次显示器，但**不写 DPI** |
| A7 | Ack 落线 | `AgentSession.cs:674` `conn.TryWrite(MessageType.HelloAck, ack.Serialize())` | 序列化见 `Messages.cs:219-244` |

> 另一条 `SendHelloAck`（`AgentSession.cs:677-705`）只在管线建好后补发使用：首次 `:368`（编码器与规划不一致时）、重建后 `:1465`。不属于首次握手 Ack。

---

## 2. Ack 发出前：显示状态写操作逐项核查

判定口径：**已触碰** = 该路径在 Ack 前调用了写显示模式/挂载虚拟屏/写 DPI/切采集后端/重建编码器/开录制设备的 API；**未触碰** = Ack 前既无直接调用、也无同步子方法调用；**间接触碰** = 只读枚举/只读探测/进程探测，可能读到显示状态但不改变它。

| 核查项 | Ack 前是否触碰 | 证据（file:line） | 备注 |
|---|---|---|---|
| 改分辨率（写物理屏/虚拟屏像素模式） | **未触碰** | 写入口 `DisplayModeControl.cs:169,199`（`ChangeDisplaySettingsExW`）、`VirtualScreen.cs:1022,1026`（`ApplyMode`）；`PerformHandshake`（`AgentSession.cs:488-587`）与 `SendRawAck`（`:649-674`）体内均无这些符号引用 | Ack 前 `_nativeSnapshot` 尚未取（取快照在 `:308`，Ack 后） |
| 改显示模式 / 拓扑（CCD `SetDisplayConfig`） | **未触碰** | 写入口 `DisplayTopology.cs:298,331,430,536,591`（`SetDisplayConfig`）；握手方法内零引用 | 拓扑提交只在 `VirtualScreen.TryEnter/TryExit/DetachVirtual` 内，均为 Ack 后调用 |
| 虚拟屏创建 / 挂载 / 摘挂 | **未触碰** | 写入口 `VirtualScreen.cs:166 TryEnter`、`:371 ApplyActiveMode`、`:518 RestoreIfStuck`、`:587 DetachVirtualIfAttached`、`:705 TryExit`；握手方法内零引用 | `VirtualScreen.Active/Confirmed/VirtualDeviceName`（`:98,101,107`）是纯属性读；Ack 前没有读它们的代码路径 |
| DPI / 缩放改写 | **未触碰** | `DpiReading.cs` 全文件无写 API（自述见 `:10-23`）；未调 `SetProcessDpiAwareness`、未写注册表 DPI 键、未调 `DisplayConfigSetDeviceInfo`；唯一写兼容方法 `RefuseSet`（`:197-204`）不在握手路径 | Ack 前 `:669` 的 `PercentOf` 是**只读**读取，归入间接触碰（读值） |
| 采集帧率切换 | **未触碰** | 帧率只是内存字段 `_maxFps`（`AgentSession.cs:557`）；采集后端 `_capture`/`_encoder` 在 Ack 前为 null，无后端可切 | 帧率封顶比较要等 `StartPipeline`（`:791-798`） |
| 采集模式切换（DXGI/GDI/gdigrab 选择） | **未触碰** | 后端选择逻辑在 `StartPipeline`（`AgentSession.cs:836-1033`）；Ack 前未进入该方法 | 安全桌面判断 `Desktop.SecureDesktop.IsSecure` 也只在 `:836-837` 读取 |
| 编码器参数重建 / 编码器起管 | **未触碰** | 握手路径仅 `PlanCodec()` 选枚举（`:589-605`）+ `HevcAvailable()` 列编码器（`:608-624`）；`H264Encoder` 实例化/`Start`/`StartGrab`/`StartGdi` 均在 `StartPipeline`（`:853,929,1026`） | `HardwareSupportsTrueColor` 是一次性 lavfi 黑帧探测（`H264Encoder.cs:131-168`），不是在线编码器重建 |
| 屏幕录制 / 抓取设备打开 | **未触碰** | GDI 设备句柄 `GetDC` 在 `GdiCaptureSource` 构造（`ScreenCapture.cs:254`）；DXGI 输出解析在 `DxgiOutputs.Resolve`（`AgentSession.cs:909`）；均属 Ack 后 `StartPipeline` | Ack 前无任何抓屏设备句柄获取 |
| 显示器电源（息屏/点亮） | **未触碰** | `PowerControl.MonitorOn` 在 `AgentSession.cs:292`（Ack 后自检）；`BeginSession` 保活线程在 `:342`（Ack 后） | WM_SYSCOMMAND `SC_MONITORPOWER`（`PowerControl.cs:12-18`）握手期未发 |
| 显示器枚举（只读，对照项） | **间接触碰（只读）** | `Monitors.Enumerate()`：`EnumDisplayMonitors`/`GetMonitorInfoW`/`EnumDisplaySettingsW(ENUM_CURRENT_SETTINGS)`（`ScreenCapture.cs:34,37,77,100-150`）；`DpiReading.ReadOne` 只读 | 只读枚举不改模式；枚举结果直接进 Ack 的 `Monitors` 列表 |
| ffmpeg 进程探测 | **间接触碰（进程探测，不碰显示）** | `Ffmpeg.GetEncoders`（`Ffmpeg.cs:31,39`，`ffmpeg -encoders`）；`H264Encoder.ProbeEncoder`（`H264Encoder.cs:135-152`，lavfi 黑帧 0.1s） | 子进程退出即回收；不挂载采集设备、不改系统显示 |

**小结：** Ack 前的全部外部交互 = TCP 收发、密码学运算、ffmpeg 编码器列表/黑帧探测、本地文件与只读显示枚举；没有任何一条写显示状态的调用链。

---

## 3. `_monitors` 枚举时机与 MonitorInfo 字段来源

### 3.1 枚举时机（本会话内）

| 时机 | 位置 | 说明 |
|---|---|---|
| 进程启动基线（早于首个 Hello） | `AgentEntry.cs:159` `Monitors.Enumerate()` | 进程级自检枚举，不属握手链路 |
| **握手 Ack 前** | `AgentSession.cs:490` `_monitors = Monitors.Enumerate();` | 这份列表被 `:660` 直接带进 Ack |
| Ack 后自检（仅恢复粘屏分支） | `AgentSession.cs:272-277` | `RestoreIfStuck` 命中后重枚举 |
| Ack 后偏好恢复成功 | `AgentSession.cs:747-753` | 虚拟屏档落地后重枚举并定位虚拟屏索引 |
| 管线内拓扑/看门狗刷新 | `AgentSession.cs:1518,1553,1988,2717,2867,2902` 等 | 均在出帧阶段 |

### 3.2 字段赋值位置（`src/LanRemote.Agent/Capture/ScreenCapture.cs:100-150`）

| 字段 | 赋值行 | 来源 API / 只读性 |
|---|---|---|
| `X` | `:117` `source.Left` | `GetMonitorInfoW` 矩形（`EnumDisplayMonitors` 回调），只读 |
| `Y` | `:118` `source.Top` | 同上 |
| `Width` | `:119` `source.Right - source.Left` | 同上 |
| `Height` | `:120` `source.Bottom - source.Top` | 同上 |
| `Primary` | `:121` `dwFlags & MONITORINFOF_PRIMARY` | 同上 |
| `Hz` | `:122` `CurrentRefreshHz(info.szDevice)` → `:82-98` `EnumDisplaySettingsW(ENUM_CURRENT_SETTINGS, dmDisplayFrequency)` | 只读读当前模式刷新率；读不到返回 0 |
| `ScalePercent` | `:123` `dpiRead.Percent` | `DpiReading.ReadOne`（`DpiReading.cs:102-147`），只读 |
| `Dpi` | `:124` `dpiRead.Dpi` | 同上 |
| `Name` | `:125` `info.szDevice`（兜底 `DISPLAY{n}`） | `GetMonitorInfoW` 设备名 |

【事实】Ack 报文里的 `ScalePercent`（消息级，`AgentSession.cs:669`）在发 Ack 时由 `DpiReading.PercentOf` **当场重读**，与 `MonitorInfo.ScalePercent`（枚举时快照）是两路读取；两者都只读。

### 3.3 序列化排版（`src/LanRemote.Shared/Messages.cs`）

- 记录前缀 `Write`（`:35-43`）：`I32 X, I32 Y, U16 W, U16 H, U8 Primary, Str Name`。
- 【事实】`Hz / ScalePercent / Dpi` **不插进单条记录中间**，而是消息末尾的并行尾段 `WriteTail`（`:46-51`）：每台屏 3 个 U16（Hz/Scale/Dpi）。
- Ack 序列化顺序（`:219-243`）：Status U8 → Encrypted U8 → HostName Str → Codec U8 → ActiveMonitor U8 → Fps U8 → Count U8 → 逐条 `m.Write(w)`（`:229`）→ Message Str → Capabilities U16 → DeviceId Str → BuildTicksUtc I64 → AppVersion Str → ClientPackagePath Str → ClientPackageSize I64 → ScalePercent U16 → ClockAligned U8 → ClockOffsetMs I32 → 逐条 `m.WriteTail(w)`（`:242`）。
- 解析侧全部带 `Remaining` 兜底（`:261-280`）：旧短载荷缺字段时缺省 0，不抛异常。

---

## 4. Ack 后 → 首次出帧前：时序点（对照用户假设的「刚控屏就出手」）

`PerformHandshake()` 在 `AgentSession.cs:203` 返回（Ack 已落线），之后按以下顺序：

| 时序 | 动作 | 位置 | 显示写性质 |
|---|---|---|---|
| P1 | `_running = true` | `:209` | 内存状态位 |
| P2 | 接管旧会话（收旧 ffmpeg 管道） | `:217` `TakeoverPreviousSession()`（`:436-476`） | 杀旧编码子进程；旧会话 finally 走自己的 Teardown 恢复显示，不在本会话握手线内 |
| P3 | 挂进程退出清理钩子 | `:221` `HookProcessExitCleanup()` | 注册回调，不立即写显示 |
| P4 | 开排障档案 | `:224` `OpenSessionDiag()` | 文件日志 |
| P5 | 自检摘残留虚拟屏 | `:232-250` `VirtualScreen.DetachVirtualIfAttached(...)`（仅非末位控制端/无活动虚拟屏时跳过，`:234`） | **显示写（摘挂）**，Ack 后 |
| P6 | DPI 残留快照改名提示（只读口径） | `:253-261` `DpiReading.NotifyResidualSnapshot(...)` | 文件改名 + 只读，不改 DPI |
| P7 | 自检恢复粘屏物理屏 | `:266-285` `VirtualScreen.RestoreIfStuck(...)`，命中后 `:272` 重枚举、`:279` `DxgiOutputs.Reset()` | **显示写（拓扑/模式恢复）**，Ack 后 |
| P8 | 自检点亮显示器 | `:290-300` `PowerControl.MonitorOn(...)` | 显示器电源写，Ack 后 |
| P9 | 物理屏原生分辨率快照 | `:304-319` `NativeResolutionProbe.CapturePrimary()` | 只读 `EnumDisplaySettings`（`NativeResolutionProbe.cs:59-99`），不落协议不写注册表 |
| P10 | 帧率基线 | `:323` `_modeRefreshHz = _nativeSnapshot?.NativeRefreshHz ?? 0` | 内存字段 |
| P11 | 恢复上次显示偏好档 | `:327-334` `RestorePreferredDisplay()`（`:714-766`）→ `VirtualScreen.ApplyActiveMode` / `TryEnter`（`:733-734`） | **本会话第一次真正挂载虚拟屏 + 套模式 + CCD 提交**，Ack 后；成功后 `:739` 息屏、`:747` 重枚举 |
| P12 | 会话保活（防睡眠/防空闲关屏） | `:342` `PowerControl.BeginSession()` | 执行状态位 + 后台线程，Ack 后 |
| P13 | 建采集/编码管线 | `:345` `StartPipeline(_monitorIndex)`（`:768` 起） | 录制设备打开与编码器起管：gdigrab `:866`、DXGI `:909/:941`、GDI 源 `:1025`、编码器 `Start` `:1036`，均在 Ack 后 |
| P14 | 编码尺寸/真彩回执、二次补发 Ack（条件性） | `:350-369` | 管线就绪后的控制回执，非首握手 |
| P15 | 抓屏线程/看门狗线程启动 | `:371-381` | 线程启动；首帧由 `CaptureLoopGuarded` 产出 |
| P16 | 接收循环 | `:408` `ReceiveLoop()` | 此后才处理控制端下行指令（切档/息屏/锁屏等） |

【事实】进程启动时还有一次更早的残留清理：`AgentEntry.cs:135` `VirtualScreen.DetachVirtualIfAttached(...)`，发生在 `server.Start()`（`:186`）之前，是进程级基线清理，**不是被本次 Hello/Ack 触发**，也不在会话握手方法内。

---

## 5. 记录字段错位：来源分析与反编译快照比对

### 5.1 已捕获快照的排版演进（只读反编译目录 `docs/closeout/`）

| 快照 | MonitorInfo 记录前缀 | Ack 尾部字段 | 位置 |
|---|---|---|---|
| `_r1-decomp-dist3`（最旧） | `I32 X,I32 Y,U16 W,U16 H,U8 Primary,Str Name`，无 Hz/Scale/Dpi | 到 `BuildTicksUtc` 为止；无 AppVersion/包路径/包大小/ScalePercent/时钟/监控尾段 | `_r1-decomp-dist3/LanRemote.Shared/MonitorInfo.cs:23-44`、`HelloAckMessage.cs:35-53` |
| `_r1-decomp-dist1` / `dist2` | 同上前缀，无 Hz/Scale/Dpi | 尾部追加 `AppVersion Str / ClientPackagePath Str / ClientPackageSize I64 / ScalePercent U16`，均带 `Remaining` 兜底 | `_r1-decomp-dist1/.../MonitorInfo.cs:23-44`、`HelloAckMessage.cs:45-67` |
| `_r1-decomp-test`（最新） | 前缀不变；Hz/Scale/Dpi 走并行尾段 `WriteTail/ReadTail` | 尾部再加 `ClockAligned U8 / ClockOffsetMs I32` + 监控并行尾段 | `_r1-decomp-test/.../MonitorInfo.cs:31-66`、`HelloAckMessage.cs:51-79,137-143` |
| 反编译被控端 `_r1-decomp-agentdll`（现场部署件对应） | 枚举侧已填 Hz/Scale/Dpi（`Monitors.cs:152-163`）；握手方法与当前源码逐行同构 | `SendRawAck` 字段同当前 `AgentSession.cs:652-672`（`AgentSession.cs:648-672`） | 握手体内同样无显示写调用 |

【事实】git 历史中 `Messages.cs` 仅有两个提交：基线 `8d61b1e`（前缀、无 Hz）与 `0270e18`（尾部追加 ScalePercent）；HEAD 版本记录前缀仍是 `I32 X,I32 Y,U16 W,U16 H,U8 Primary,Str Name`，Hz/Scale/Dpi 的并行尾段是**当前工作区未提交改动**（`git diff HEAD -- src/LanRemote.Shared/Messages.cs`）。

### 5.2 「Hz 被写进记录中间」的可能来源

- 【事实】当前工作区代码不存在该写法：`Hz` 只出现在 `WriteTail`（`Messages.cs:46-51`），`Write` 记录前缀（`:35-43`）没有 Hz。
- 【推断】若现场旧二进制是某个**未提交的中间迭代**构建的：当时 `MonitorInfo.Write()` 很可能曾在 `U8 Primary` 与 `Str Name` 之间内联写出 `U16 Hz`（乃至 `U16 ScalePercent/U16 Dpi`）。新控制端的 `Read` 按现行前缀在 `U8 Primary` 后直接读 `Str(Name)`（`Messages.cs:61-62`），会把内联的 Hz U16 当成 Name 的长度前缀 → Name 长度变成垃圾值 → 后续字节整体移位，表现为「记录字段错位」。这是唯一能在记录中间制造错位的代码层机制。
- 【未知】该内联中间版是否真的被构建并部署到现场：本次捕获的 4 份反编译快照（dist1/2/3/test）前缀都没有内联 Hz；git 中也找不到对应提交。现场到底是「旧被控端发新格式 / 新控制端按旧格式读」还是反过来，需要抓现场 Ack 原始字节（hex）核对长度与字段偏移才能定性——本次核查受只读约束、未连真机，未取到线上报文。

### 5.3 错位与「显示扰动」的关系

- 【事实】Ack 载荷由 `SendRawAck` 内存字段序列化产生（`AgentSession.cs:652-674`）；握手链路上不存在改分辨率/虚拟屏/DPI/采集模式的调用，因此**没有代码路径能让显示侧动作改变 Ack 里的 X/Y/W/H/Name/Hz 排版**。
- 【事实】记录几何值（X/Y/W/H/Primary/Name）来自只读枚举（§3.2）；即便 Ack 前桌面拓扑被外部因素改变，也只会改变枚举到的数值，不会改变字节排版。
- 【推断】现场错位若与中间版内联字段有关，根因是两端构建产物的协议排版不一致（版本混部），属于协议兼容问题；应优先核对现场被控端 exe 的 `AppVersion/BuildTicksUtc` 与控制端是否同版，并按 §5.2 的偏移假设比对 Ack 首条记录字节。

---

## 6. 三态证据清单

### 【事实】
1. 握手入口 `AgentServer.cs:66 → :97 → :104`，会话线程跑 `AgentSession.Run`；`DisplaySessionState.Acquire()` 仅计数（`AgentSession.cs:190`，`DisplaySessionState.cs:24-32`）。
2. `PerformHandshake`（`AgentSession.cs:488-587`）顺序：枚举 `:490` → 挑战 `:495` → 读 Hello `:501` → 类型校验 `:512` → 解析 `:521` → 版本 `:529` → 认证 `:535-537` → 版本告警 `:547` → 索引/帧率/剪贴板 `:552-558` → 时钟 `:562-567` → Busy `:569` → `PlanCodec` `:576` → `SendRawAck` `:577`。
3. `SendRawAck` 仅做包查找/能力位/设备身份/时间戳/只读 DPI 读取后序列化落线（`AgentSession.cs:649-674`）。
4. 握手方法与 `SendRawAck` 体内无 `VirtualScreen` / `DisplayModeControl` / `DisplayTopology` / `PowerControl` 写 API 引用；写显示 API 的符号清单见 §2 表。
5. 采集后端 `_capture`/`_encoder` 在 Ack 前为 null；后端选择、设备打开、编码器起管全部位于 Ack 后的 `StartPipeline`（`AgentSession.cs:768-1037`）。
6. `MonitorInfo` 记录前缀跨所有捕获快照保持 `I32 X,I32 Y,U16 W,U16 H,U8 Primary,Str Name`；Hz/Scale/Dpi 在现行代码中位于消息级并行尾段（`Messages.cs:35-51,229,242,259,279`）。
7. 反编译现场件 `_r1-decomp-agentdll` 的握手方法与当前源码同构，握手体内同样无显示写调用（`AgentSession.cs:485-561,648-672`）。

### 【推断】
1. 现场「记录字段错位」是两端二进制协议排版不一致（版本混部），不是握手期间显示状态被扰动。
2. 错位的代码层机制：若某中间版把 Hz（及可能的 Scale/Dpi）内联进记录前缀，新解析端会把内联 U16 误当 Name 长度前缀，导致整条记录移位。
3. `HevcAvailable` / `HardwareSupportsTrueColor` 的 ffmpeg 探测虽然在 Ack 前 spawn 子进程，但只读编码器能力，不构成采集/显示状态变更。

### 【未知】
1. 现场在线被控端的确切版本与 Ack 原始字节；内联 Hz 中间版是否真实部署过，本次材料无法证实或证伪。
2. 错位方向（旧被控端 → 新控制端读，还是新被控端 → 旧控制端读）需线上 hex 报文核对。
3. 除记录前缀外，是否存在 Ack 尾部新增字段（ClockAligned/ClockOffsetMs/监控尾段）与旧端 `Remaining` 兜底失配的情形，需对照现场载荷长度确认。

---

## 7. 复核建议（供主代理，不在本次只读范围内执行）

1. 抓现场 HelloAck 首条记录字节：按 `U32 X, U32 Y, U16 W, U16 H, U8 Primary, U16 NameLen` 核对 Name 长度前缀是否落在合法设备名（`\\.\DISPLAYxx`）区间；若长度异常偏大，即命中 §5.2 内联字段假设。
2. 比对两端 `VersionStamp.Version`（当前 `1.1.11`，`VersionStamp.cs:16`）与 `BuildTicksUtc`，确认是否混部。
3. 部署前回归：用 `tools/UnitTests` 既有「旧布局记录不崩 / 截尾段不崩 / 双屏尾段不串屏」用例（`tools/UnitTests/Program.cs:244-302`）覆盖新旧二进制互解析。
