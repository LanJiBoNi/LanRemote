# LanRemote 架构总纲（SPEC）

> 本文件是**唯一规格来源**。任何代码改动先对照这里；文档与代码冲突时以本文件为准，并立刻修文档。
> 版本：2026-12-11 · 适用范围：`src\LanRemote.*`

---

## 0. 一句话定位

一套**同一个软件、两种角色、可互调**的局域网远控。角色只有两个：

| 角色 | 做什么 | 不做什么 |
| --- | --- | --- |
| **Controlled（被控端）** | 抓屏、编码、注入输入、暴露本机能力 | 不渲染远端画面、不发起连接 |
| **Controller（主控端）** | 连接、解码、呈现、采集本机输入并发送 | 不抓自己屏幕、不被别人注入 |

**同一份代码，用角色参数启动**：`--role=controller` / `--role=controlled`。
两个角色共用一个会话协议、一套加密、一份消息定义；差异只体现在"装配了哪些能力模块"。

**当前测试基线（写死在本机，变更需改这里 + 通知）**

- 主控机 = 本机（环境 `LAN`，`client:582478:4281963605395684`）
- 被控机 = **MENGYAN**（环境 `client:582478:1202207349613290`）
- 因此本机默认 `--role=controller`，MENGYAN 默认 `--role=controlled`。
- 回环自测（同一台机器同时起两端）仍然允许，用 `--role` 显式指定，不依赖默认值。

---

## 1. 分层与依赖方向（硬约束）

```
        ┌─────────────────────────────────────────────┐
        │  应用层  LanRemote.Client / LanRemote.Agent  │  ← 只做装配与 UI/宿主
        └───────────────────┬─────────────────────────┘
                            │ 单向依赖
        ┌───────────────────▼─────────────────────────┐
        │  能力层  Capture / Encode / Decode / Present │  ← 可替换实现，接口隔离
        │          Input / Files / Clipboard / Power   │
        └───────────────────┬─────────────────────────┘
                            │ 单向依赖
        ┌───────────────────▼─────────────────────────┐
        │  契约层  LanRemote.Shared（协议/消息/策略）    │  ← 不依赖任何上层
        └─────────────────────────────────────────────┘
```

**依赖规则（违反即视为缺陷，审查时直接打回）**

1. `Shared` 不允许 `using LanRemote.Client/Agen t`，也不允许引用 WPF、`System.Windows`、ffmpeg 进程、Win32 输入注入。
2. 能力层不允许直接读写 UI 控件；对外只暴露"输入 → 输出"的纯接口 + 回调。
3. 应用层不允许自己拼协议字节、不允许自己算编解码参数；只能调契约层与能力层接口。
4. **同层之间不许横向直接调用**（例如 `Capture` 不能调 `Encode`），必须由应用层装配（组合根）。

---

## 2. 契约层规格（`LanRemote.Shared`）

### 2.1 协议（不可随意改）

- 传输：单条 TCP，消息 = `长度 + 类型 + 载荷`；载荷逐条 AES-256-CTR。
- `Protocol.cs` 里的**消息类型编号是线上协议**，一旦发布不得复用、不得改号，只能新增。
- `Messages.cs` 里的结构字段顺序即序列化顺序，**只允许在尾部追加字段**；删除/改序属于破坏性变更。
- 握手包含：协议版本、能力位（Capabilities）、时钟对齐。**时钟对齐是画面延迟统计的基础**，不得绕过。

### 2.2 策略（纯函数，必须可单测）

| 类型 | 职责 | 现状 |
| --- | --- | --- |
| `Video.QualityLadder` | 帧率档位与升降档规则 | 本轮已抽出，可单测 |
| `Video.RenderSizePolicy` | 编码/渲染尺寸 = 模式 ∩ 上限，宽高必偶数 | 本轮已抽出，可单测 |
| `Roles.PeerRole` / `RoleProfile` | 角色解析与持久化 | 本轮已落地 |

**纯策略的验收口径**：不依赖 UI、不依赖进程、给定输入必须给确定输出，能在 `LanRemote.Tests` 里跑。

---

## 3. 能力层规格

| 模块 | 输入 | 输出 | 允许替换 |
| --- | --- | --- | --- |
| Capture（DXGI/GDI） | 显示器序号、目标 fps | 帧（GPU 纹理或 GDI 位图） | 是，接口 `IScreenCapture` |
| Encode | 帧、fps、码率、色度 | Annex-B 码流包 | 是（NVENC/QSV/AMF/软编） |
| Decode | 码流包 | BGRA 帧回调 | 是（ffmpeg CLI / 未来 MF） |
| Present | BGRA 帧 | 上屏 | 是（WriteableBitmap 为基线） |
| Input（采集/注入） | 本机事件 / 远端事件 | 远端事件 / 本机注入 | 是 |

**禁止事项（血泪教训，别再试）**

- ❌ D3D9Ex + `D3DImage` 手工互操作做呈现。本机实测：`SYSTEMMEM/OFFSCREEN/DYNAMIC` 纹理创建恒 `INVALIDCALL`，锁 RT 表面写入必崩 `0x80131506`。文件已删除，证据在 `docs\perf\Probe\`。
- ❌ 在 `DispatcherPriority.Render` 上持续投递渲染任务。会把 WPF 合成线程挤死（节拍 197/s → 12/s）。用 `Input`。
- ❌ 在收包线程上同步写解码器 stdin。会顶住 TCP 窗口，编码端积压，表现为"帧率爬坡/周期性卡死"。必须走有界队列 + 独立写线程。
- ❌ `hwdownload,format=bgra`。NVDEC 硬件帧只能下载成 `nv12`（4:2:0）或 `yuv444p`（4:4:4），写错滤镜链起不来且进程不退，表现为永久黑屏。

---

## 4. 性能与能耗预算（可测量、可回归）

以 3440×1440 采集、60 fps、真彩 4:4:4 为基准场景（本机 RTX 5070 回环）：

| 指标 | 预算 | 当前实测 | 判定 |
| --- | --- | --- | --- |
| 客户端 CPU | ≤ 30% 单核 | 20~26% | ✅ |
| 写图耗时 | ≤ 2 ms/帧 | 0 ms | ✅ |
| GC2 | ≤ 5 次/分钟 | 0~1 次/全程 | ✅ |
| 稳态显示帧率 | ≥ 58 fps | 56~59 fps | ⚠️ 接近 |
| 画面延迟 | ≤ 60 ms | 15~47 ms | ✅ |
| 收包速率 | = 编码速率 | 26~52/s（编码端 60/s） | ❌ **未达标** |

**未达标项的唯一已知断点**：编码端每秒入队 60 包，客户端只收到 26~52 包且随时间爬坡。
已排除：解码吞吐、CPU 缩放、GC、WPF 位图通道、喂帧阻塞、窗口遮挡。
下一步要加的两个计数器见 §7。

---

## 5. 一个软件、两种角色（2026-12-11 定稿，推翻旧 P1→P4 路线）

### 5.1 结论

- 产品只有一个：**`LanRemote.exe`**。它本来就是一套软件，之前按"控制端/被控端"拆成两个 exe 是开发期的临时切分，现已合回。
- 角色不再是"启动哪个 exe"，而是启动参数与档案：`--role=controller` 起 WPF 主控台，`--role=controlled` 起被控服务（无窗口，同一进程内直接跑 `AgentEntry`）。
- 合并发生在**宿主层**（`Program` 按角色装配），没有把 `MainWindow` 和 `AgentSession` 揉成一团——这才是"高内聚低耦合"的做法。谁想把两个大一统类合并，直接按 §6.3 驳回。

### 5.2 真实装配关系

```
LanRemote.exe   (src\LanRemote.Client，AssemblyName=LanRemote)
├── --role=controller → WPF Application + MainWindow + VideoPipeline
└── --role=controlled → LanRemote.Agent.AgentEntry.Run(args)   ← 与老被控端同一份实现

LanRemote.Agent.exe  ← 兼容外壳（Shim.cs），Main 只有一行：return AgentEntry.Run(args);
```

为什么保留这个 shim（这是"不能随手删"的决定）：

1. 服务安装走 SCM，注册的镜像路径是 `LanRemote.Agent.exe`，删了会让已装服务的机器开机即失效。
2. 自更新推送的包也是 `LanRemote.Agent.exe`；改成推单 exe 要动 `SelfUpdater` 与 `build.ps1` 的打包，属于独立一步，不能顺带做。
3. 已部署机（历史部署路径 `E:\Agent`，非源码位置）的快捷方式/计划任务都指向旧名。

### 5.3 角色纪律（违反即缺陷）

- 一台机器同一时刻只跑一个角色进程；不做同进程热切换（换角色＝重启，参数或档案决定）。
  理由：热切换要求会话可完整销毁重建，而 WPF 在有活跃会话时不能安全卸载窗口，收益低、崩溃风险高。
- 基线固定：**本机（LAN）＝主控机，MENGYAN＝被控机**（见 `INDEX.md` §1）。
- 回环自测必须显式写 `--role=`，不许吃默认值——否则多机实测时连错机器都看不出来。
- `--remember-role` 才把身份写进 `role.json`；不带这个开关只影响本次进程，避免"试一下"永久改身份。
- 参数口径按角色区分，不许交叉：主控是 `host port token [fps]`，被控是 `--token/--fps/--capture`。

### 5.4 仍然分开、且应当分开的东西

| 分开的部分 | 为什么不能合并 |
| --- | --- |
| `ClientSession`（主动连）与 `AgentSession`（被动听） | 连接方向、生命周期、失败语义相反；合并＝第二个 4400 行上帝对象 |
| `MainWindow` 与 `AgentEntry` | UI 线程模型只属于主控；被控必须能在无桌面会话下跑 |
| 采集/编码 与 解码/呈现 | 依赖的硬件路径不同（NVENC vs NVDEC+WPF），混在一起会让任一侧改动静默影响另一侧 |

### 5.5 本轮之后的待办（不是"必须现在做"）

- 自更新改为推送 `LanRemote.exe`（当前推 `LanRemote.Agent.exe`，走 shim 仍可用）。
- `Session` 的协议/加密/心跳/时钟对齐抽到 `Shared`（纯内部重构，不影响上面结论）。
- 双向同时在线互控（A 控 B 同时 B 控 A）——需要先解决同一进程双会话的端口与 token 隔离。

---

## 6. 可改 / 不可改清单（审查基线）

### 6.1 可以放心改（低风险，有测试兜底）

| 项 | 位置 | 为什么能改 |
| --- | --- | --- |
| 帧率档位与升降档规则 | `Shared/Video/QualityLadder.cs` | 纯函数，档位是本地策略，不进协议 |
| 渲染/编码尺寸规则 | `Shared/Video/RenderSizePolicy.cs` | 纯函数，有单测锁定"不放大/等比/偶数/上限" |
| 渲染上限/缩放滤波 | `MainWindow.ResolveVideoSize`、`H264Decoder` 的 `LR_SCALER`/`LR_MAX_RENDER` | 本地呈现参数，不影响对端 |
| 日志格式、统计字段 | `MainWindow.UpdateStats`、`Log` | 只影响可观测性 |
| 自适应阈值（220ms/60ms 等） | `MainWindow.AdaptiveTick` | 本地策略，须同步更新预算表 |
| UI 布局与文案 | `Ui/MainLayout.cs` | 与协议/能力解耦 |

### 6.2 改之前必须先改文档 + 加测试（中风险）

| 项 | 位置 | 为什么不能随手改 |
| --- | --- | --- |
| 解码器启动参数（hwaccel/滤波/像素格式） | `Decoding/H264Decoder.StartCore` | 一组参数强耦合：`hwdownload` 格式必须与 NVDEC 输出一致，错一个就全黑且不报错 |
| 编码器参数（GOP/slice/tune） | `Encoding/H264Encoder` | 切片数影响解码端 `-thread_type slice`；GOP 影响丢包恢复 |
| 渲染调度（tick + 帧到达补渲染） | `MainWindow.RenderPending` | 涉及 UI 线程优先级与缓冲归还，漏归还就是 11MB/帧泄漏 |
| 收包→喂帧队列 | `Decoding/H264Decoder.Push` | 同步写会阻塞收包线程，异步要有界 |

### 6.3 不可改（破坏兼容 / 已被证伪）

| 项 | 原因 |
| --- | --- |
| `Protocol` 消息类型编号 | 线上协议，改了旧版本就连不上，必须新增号段 |
| `Messages` 字段顺序 | 同上；只能尾部追加 |
| 握手能力位语义 | 决定对端走哪条通路（真彩/虚拟屏/文件） |
| D3D9 互操作呈现路线 | 本机不可用，证据在 `docs\perf\Probe\`，别再开 |
| `dist\` 内 PDB 的旧源码路径 | 仅调试符号，运行无影响；重新 `-Publish` 才有意义 |

---

## 7. 已知缺陷清单（D1–D13 + 待办 T1/T2/T3）

> 状态口径：**已完成**（有回归证据）／**进行**（修复中，证据未闭合）／**未测**（缺真机或场景证据，暂不下结论）／**不支持**（范围决策已关闭，见 D0）／**另一 Agent 处理中**（归属模块不在本批边界内，结论以其批次为准，本批不写已修/未修）。
> 证据落点：`文件:行` 或 `文档名` / `docs/perf/result-*.txt`；拿不准的标"未测"并写明缺什么证据。

| # | 现象 | 状态 | 归属模块 | 证据落点 | 下一步 |
| --- | --- | --- | --- | --- | --- |
| D1 | 客户端收包 26~52/s，编码端入队 60/s；统计口径疑似错误（`个/5s` vs `个/s`） | 进行（计数器口径修复中，定性未闭合） | 传输层 | `Agent/AgentSession.cs` 发送循环；`Client/ClientSession.cs` 收包统计；`SPEC §4` 预算表 | 被控端补"实际写 socket 包数/字节数 + 发送队列深度"计数器；稳态收包 = 编码 ±1 包/s，60s × 3 轮 |
| D2 | 帧率 30~40 秒才爬到 60 | 进行（与 D1 同源） | 传输层 / 自适应 | `Agent/AgentSession.cs`；`Client/MainWindow.AdaptiveTick` | 先修 D1；启动 5s / 30s / 稳态三段取值，不用 30s 单轮均值判达标 |
| D3 | 自适应降档曾断崖 60→30 | 已完成 | 策略层 | `Shared/Video/QualityLadder.cs`；纯策略单测全绿 | 回归不掉连续档（45/50/40） |
| D4 | 3440 宽被缩到 2560 再放大，观感偏软（二次重采样） | 另一 Agent 处理中 | 采集/编码 · 呈现 | `Agent/Encoding/H264Encoder.cs` 端侧缩放链；`Client/MainWindow.cs` 的 `ResolveVideoSize` | 结论以另一 Agent 批次为准；方向：被控端按控制端窗口像素编码，解码端零缩放 |
| D5 | 4K 原生渲染 WPF 位图通道只有 12~20fps | 另一 Agent 处理中 | 呈现 | `Client/MainWindow.RenderPending`；`Decoding/H264Decoder.cs` | 结论以另一 Agent 批次为准；暂以 2560 上限规避，GPU 呈现（非 D3D9 路线）另立 ADR |
| D6 | 物理屏熄不掉（0.6s 被挂回，连摘 4 次失败），待 CCD 拓扑替换 `ApplyMode` | 另一 Agent 处理中 | 息屏 / 隐私屏 / 拓扑 | `Agent/SystemTools/DisplayTopology.cs`、`VirtualScreen.cs`、`PowerControl.cs` 息屏段；`Agent/Desktop/SecureDesktop.cs` | 结论以另一 Agent 批次为准；验收：息屏 10 分钟不掉线、可唤醒 |
| D7 | 虚拟屏花屏（ddagrab pitch 错位），已绕过退回 DISPLAY1 | 另一 Agent 处理中 | 采集 / 虚拟屏 | `Agent/Capture/ScreenCapture.cs`；`Agent/SystemTools/VirtualScreen.cs` | 结论以另一 Agent 批次为准；按实际 pitch 取帧，不再退主屏 |
| D8 | 4:4:4 偶发 30fps + 1000~2000ms，根因未定 | 未根治（复现过一次） | 编码 / 会话 | `Agent/Encoding/H264Encoder.cs`；`Agent/AgentSession.cs`；`docs/perf/result-*.txt` | 兜底：软编禁 4:4:4 + 延迟看门狗；定位触发条件（疑似某次重建后 ffmpeg 管道积压）；4:4:4 连续 30 分钟不降档 |
| D9 | `StatsMessage` 采集/编码/积压三项恒发 0 | 进行（计数器口径修复中） | 会话 / 可观测性 | `Agent/AgentSession.cs:1155-1157`（`CaptureUs/EncodeUs/QueuedFrames = 0`） | 补真值并在 tooltip 展示；不得再发 0 冒充 |
| D10 | UAC 安全桌面点击被系统按设计丢弃；画面可见（安全桌面可切 GDI 逐帧采集），点击/注入不可用（UIPI 与安全桌面按设计丢弃） | 未测 / 范围待定（D0 决策未拍板） | 输入 · 安全桌面 | `Agent/Input/InputInjector.cs`；`Agent/Desktop/SecureInputAgent.cs`、`SecureDesktop.cs`；`docs/uac1.png`/`uac2.png` | 按 D0-1 结论：做内核虚拟键鼠则排加载验证闭环；不做则写进"明确不支持"清单 |
| D11 | 游戏内注入不可见（Raw Input `hDevice=0`、带 injected 标记）；VHF 未加载，卡点 Secure Boot / 测试签名 / ACE | 未测 / 范围待定（D0 决策未拍板） | 输入 · 内核备选 | `tools/VirtualHid/*`；`Agent/Input/Hid/*`；《虚拟HID键鼠-实现与验证.md》 | 同 D10；范围外则记录为不支持 |
| D12 | 单 exe 合并后 `ConsoleSupport` 是否抢远程键盘，未实测 | 未实测 | 工程 / 控制台 | `Agent/ConsoleSupport.cs`；`Client/Program.cs`；`Agent/AgentEntry.cs` | 实测"远程点得动"；服务 worker 跳过接控制台路径（`CREATE_NO_WINDOW`） |
| D13 | 自更新仍推 `LanRemote.Agent.exe`（兼容外壳） | 进行（走 shim 可用，未改推单 exe） | 自更新 / 打包 | `Client/ControlCenter.cs:349`（`remoteName`）；`Agent/SelfUpdater.cs`、`Agent/ClientPackage.cs`；`Agent/Shim.cs:9` | 自更新改推 `LanRemote.exe`；备份/覆盖/重启/回连三段 + 看门狗还原 `.bak` |
| T1 | 常规 5 项：开机自启收尾、远程开机 WoL、防休眠开关、文件拖拽浮窗、剪贴板图片/文件识别 | 未做（待办） | 交付形态 | 服务安装 `Agent/Service/ServiceInstaller.cs`；其余尚无独立落点 | 逐项落地并纳入 TestSuite 或手工验收 |
| T2 | 网络加固：仅私网来源、连接码错误限流、Token 明文改 DPAPI | 已完成（代码 + 单测；真机 MENGYAN 回归待跑） | 传输安全 | `Shared/Roles/SourceAddressPolicy.cs`；`Shared/Roles/AuthRateLimiter.cs`；`Agent/AgentServer.cs`；`Client/Net/ProtectedToken.cs`、`DeviceStore.cs`；`AgentOptions.cs`（`--allow-public-source` 排障例外） | 私网校验 / 限流 / DPAPI 三项均已落地：默认仅私网/本机/组网来源；5 次错码后指数锁定；`client.json` 连接码 `dpapi:` 密文（旧明文兼容、再保存自动加密） |
| T3 | 真虚拟显示器路线：自研 IddCx vs 现成 VDD，未定稿（属虚拟屏路线） | 另一 Agent 处理中 / D0 决策待定 | 虚拟屏路线 | `Agent/SystemTools/VirtualScreen.cs`；现成 VDD 试用目录为历史部署路径 `E:\Agent\vdd`（非源码位置） | 书面结论：做 / 不做 / 用哪条；结论以另一 Agent 批次与 D0 决策为准 |

> 边界提示：D4/D5/D6/D7 及息屏/隐私屏/虚拟显示器驱动相关结论，归另一 Agent 单独负责；本批只登记编号、归属与现状入口，不替其下"已修/未修"结论。

---

## 8. 测试与验收口径

1. **构建**：`.\build.ps1 -Configuration Release` 必须 0 错误。当前基线：0 错误，仅 2 个已知警告（`src/LanRemote.Agent/AgentSession.cs:72-73` 未使用字段 `_stallSeconds`/`_stallHeals`）。
2. **单测**：`dotnet run --project tools\UnitTests -c Release` 必须全绿（无 NuGet 依赖，纯控制台断言）。
3. **端到端**：`.\docs\perf\run-bench.ps1 -TrueColor $true -Seconds 40 -Tag <名> -MaxRender 2560`，
   看日志尾部的「收包 / 解码 / 显示 / 节拍 / 写图 / GC2」六项，对照 §4 预算表。
4. **回归要求**（本机约定）：涉及视频链路或呈现的改动，**至少 3 轮连击**（不同 Tag），并全量巡检界面显示；
   单轮数据不作为结论。
5. **一轮一证据（硬规则）**：
   - **性能结论必须附** `docs/perf/result-*.txt` 文件名（含 Tag、场景、取值段）；
   - **功能结论必须附**截图（`docs/*.png`）或日志行（文件:行 / 日志片段）；
   - **单轮数据不作结论**：帧率、延迟、收包速率等指标须多轮可复现；
   - **场景 A（回环基准，127.0.0.1）与场景 B（真机交付，LAN ↔ MENGYAN）分开阈值**，不得用回环数据替代真机达标；场景 B 阈值为待校准暂定值，首轮跑完按实测收敛。
6. **禁止**用"看起来更快"替代数字；所有性能结论必须附 `docs/perf/result-*.txt` 文件名。

---

## 9. 文档地图

| 文件 | 用途 |
| --- | --- |
| `docs/architecture/SPEC.md` | 本文件：规格、边界、可改/不可改、预算 |
| `docs/architecture/MODULE-MAP.md` | 现状依赖图、耦合热点、影响面矩阵 |
| `docs/architecture/DECISIONS.md` | 关键决策记录（为什么这么选，否掉了什么） |
| `docs/architecture/INDEX.md` | 查阅入口：按任务类型找文档与代码位置 |
| `docs/perf/2026-12-11-video-optimization.md` | 本轮视频链路优化实测数据 |
