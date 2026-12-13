# R1 协议对账取证：MonitorInfo 记录级双布局兼容方案（2026-12-13）

> 角色：R1 协议对账取证员。本轮**只读代码 + 出兼容方案**：未改任何源码，未 git add/commit/push，未连真机、未部署、未杀进程。
> 分支：`feat/p0abc-p1de-heal-20261212`。
> 取证范围：握手/显示信息两类消息及其记录嵌套；其余消息做同类风险盘点。
> 证据等级标记：【事实】= 源码/报文/可复现命令直接证据；【推断】= 由事实推得、未见直接证据；【未知】= 现有材料无法判定。

---

## 0. 结论摘要（先读）

1. 【事实】线上旧被控端的 HelloAck 报文里，单条显示器记录在 `Primary(U8)` 与 `Name(Str)` 之间**多了 2 个字节（偏移 28=3C、29=00）**；当前源码 `MonitorInfo.Read` 按 `…Primary, Str Name` 直读，把这 2 字节当成 Name 的 U16 长度前缀（0x003C=60），随后 `Take(60)` 越界抛 `ProtocolException 消息体长度不足`。
2. 【事实】当前工作树与所有已提交 ref（HEAD / main / feat/p2-closeout / feat/perf-trace-v1 / feat/vdd-merge-20261212）的记录前缀都是 `I32 X, I32 Y, U16 W, U16 H, U8 Primary, Str Name`，**不含**这 2 字节；线上旧二进制来自**未提交的中间工作树态**，git 历史与 stash/dangling commit 均无对应快照。
3. 【未知】这 2 字节的编码口径报文本身区分不了：候选 A = Hz U16 LE（0x003C=60）；候选 B = Hz U8(60) + 第二 U8(00，标志/保留)。单文件 bundle 内嵌托管 dll 本轮未能解出（见 §4），反编译无法定口径。**兼容方案必须两种候选都兜住**。
4. 【事实】除 MonitorInfo 记录列表外，握手/显示链路其余消息的新增字段全部走"尾部追加 + `Remaining` 兜底"，没有把字段插进固定记录中间；同类插段风险只集中在 `HelloAckMessage.Monitors` 与 `DisplayInfoMessage.Monitors` 两处（共用同一个 `MonitorInfo.Read`）。
5. 方案核心：在 `MonitorInfo.Read` 内做**记录级双布局探测回退**——先按新布局（Primary 后直读 Name）窥探判定，不满足则回退吃掉 2 字节再读 Name；探测全程只读不推进位置，越界/坏长度/不可打印不抛异常，判定失败才抛既有 `ProtocolException`。Shared 侧仅需给 `SpanReader` 增加只读窥探/位置复位能力，不引入 Win32/Process/UI/Drawing/Net.Sockets。

---

## 1. 报文基线（事实，114 字节 HelloAck payload）

> 偏移与长度已用脚本逐段累加复核，合计 = 114，与任务基线一致。来源：现场抓包，本轮不重复抓包。

| 偏移 | 字段 | 线值 | 编码 |
|---|---|---|---|
| 00 | Status | 00 (Ok) | U8 |
| 01 | Encrypted | 01 | U8 |
| 02–03 | HostName 长度 | 7 | U16 LE |
| 04–10 | HostName | `MENGYAN` | UTF-8 ×7 |
| 11 | Codec | 03 (H265) | U8 |
| 12 | ActiveMonitor | 00 | U8 |
| 13 | Fps | 3C = 60 | U8 |
| 14 | count | 01（1 台） | U8 |
| 15–18 | X | 0 | I32 LE |
| 19–22 | Y | 0 | I32 LE |
| 23–24 | W | 000A = 2560 | U16 LE |
| 25–26 | H | 4006 = 1600 | U16 LE |
| 27 | Primary | 01 | U8 |
| **28–29** | **多出的 2 字节** | **3C 00** | **未知（见 §5）** |
| 30–31 | Name 长度 | 0C00 = 12 | U16 LE |
| 32–43 | Name | `\.\DISPLAY1` | UTF-8 ×12 |
| 44–45 | Message 长度 | 0000 = 0 | U16 LE |
| 46–47 | Capabilities | 2BFF | U16 LE |
| 48–49 | DeviceId 长度 | 2400 = 36 | U16 LE |
| 50–85 | DeviceId(GUID) | 46c7f6bd-…-f3 | UTF-8 ×36 |
| 86–93 | BuildTicksUtc | — | I64 LE |
| 94–95 | AppVersion 长度 | 6 | U16 LE |
| 96–101 | AppVersion | `1.1.11` | UTF-8 ×6 |
| 102–103 | ClientPackagePath 长度 | 0 | U16 LE |
| 104–111 | ClientPackageSize | 0 | I64 LE |
| 112–113 | ScalePercent | C800 = 200 | U16 LE |

【事实】报文**已有**消息级尾段字段：Capabilities、DeviceId、BuildTicksUtc、AppVersion、ClientPackagePath、PackageSize、ScalePercent；**没有**时钟对齐块（ClockAligned/ClockOffsetMs），**没有**显示器并行尾段（count×6 字节 Hz/Scale/Dpi）。
【推断】即线上中间态的写入顺序是：记录前缀 + **记录内 2 字节 Hz** + Name；消息级 ScalePercent 已在尾部；时钟对齐与显示器并行尾段是更晚才加的。

### 1.1 崩溃链对账

【事实】当前源码读取路径：
- `src/LanRemote.Shared/Messages.cs:259` `for (…) ack.Monitors.Add(MonitorInfo.Read(ref r));`
- `Messages.cs:53–64` `MonitorInfo.Read`：`X=I32, Y=I32, Width=U16, Height=U16, Primary=U8, Name=Str`
- `Messages.cs:62` `Name = r.Str()` → `Protocol.cs:525` `Str() => Encoding.UTF8.GetString(Take(U16()))`
- `Protocol.cs:496–505` `Take(int)`：`_position + count > _span.Length` 即 `throw new ProtocolException("消息体长度不足")`（`:500`）。

【事实】偏移 27 读完 Primary 后，直读 Name 长度前缀 = 偏移 28–29 = `3C 00` → U16 LE = 60；`Remaining` 不足 60，`Take(60)` 在 `:500` 抛异常，与现场栈 `Take(Protocol.cs:500) ← Str(:525) ← HelloAckMessage.Parse` 吻合。

---

## 2. 当前源码各消息线字段顺序对账表

### 2.1 封包/分帧层（`src/LanRemote.Shared/Protocol.cs`）

【事实】
- 消息头（`ProtocolInfo.HeaderSize=5`，`:22`）：`U8 Type` + `I32 LE Length`（`:231–232`）；payload 紧随其后。
- 加密：AES-256-CTR，逐消息独立 nonce；封包/解包在 `FramedConnection.TryWrite/TryRead`（`:220–288`），不改变 payload 内字段顺序。
- 整数一律小端；字符串 = `U16 长度前缀 + UTF-8`（`SpanWriter.Str` `:471–479`；`SpanReader.Str` `:525`）；二进制块 Blob = `U32 长度前缀 + 字节`（`SpanWriter.Blob` `:464–468`；`SpanReader.Blob` `:527`）。
- `SpanReader`（`ref struct`，`:483–528`）：`Remaining` 只读属性（`:494`）；`Take` 越界即抛（`:496–505`）；**当前没有窥探（peek）、没有位置复位、没有按长度安全预览字符串的方法**。

### 2.2 握手与显示链路消息（`Messages.cs` / `Features.cs`）

| 消息 | 方向 | 线字段顺序（当前源码） | 兜底方式 | 源码位置 |
|---|---|---|---|---|
| ChallengeMessage | 被控→控 | `Bytes(Nonce 16)`, `Bytes(Salt 16)` | 定长，无字符串/列表 | `Messages.cs:76–98` |
| HelloMessage | 控→被控 | `U16 Version, U8 MonitorIndex, U8 Codec, U8 MaxFps, U8 Flags, Bytes(Response 32), [I64 ClientTicksMs], [Str AppVersion]` | 两个可选尾字段 `Remaining>=8` / `Remaining>=2` 兜底 | `Messages.cs:101–148`（写 `:118–130`，读 `:132–147`） |
| **HelloAckMessage** | 被控→控 | `U8 Status, U8 Encrypted, Str HostName, U8 Codec, U8 ActiveMonitor, U8 Fps, U8 count, [MonitorInfo 记录 ×count], Str Message, [U16 Capabilities], [Str DeviceId], [I64 BuildTicksUtc], [Str AppVersion], [Str ClientPackagePath], [I64 ClientPackageSize], [U16 ScalePercent], [U8 ClockAligned, I32 ClockOffsetMs], [MonitorInfo 尾段 ×count]` | 记录之后的消息级字段全部 `Remaining>=n` 兜底；**记录循环本身无兜底**；尾段 `Remaining>=count*6` 兜底 | `Messages.cs:219–244`（写），`:246–282`（读），记录循环 `:259`，尾段 `:276–280` |
| **DisplayInfoMessage** | 被控→控 | `U8 ActiveMonitor, U8 count, [MonitorInfo 记录 ×count], [MonitorInfo 尾段 ×count]` | 尾段 `Remaining>=count*6` 兜底；**记录循环无兜底** | `Features.cs:484–493`（写），`:495–509`（读），记录循环 `:501`，尾段 `:503–507` |
| MonitorInfo（记录前缀） | 内嵌 | `I32 X, I32 Y, U16 W, U16 H, U8 Primary, Str Name` | — | `Messages.cs:35–43`（写 `Write`），`:53–64`（读 `Read`） |
| MonitorInfo（并行尾段） | 内嵌 | 每台 `U16 Hz, U16 ScalePercent, U16 Dpi`（6 字节） | 消息级 `Remaining>=count*6` 兜底 | `Messages.cs:46–51`（`WriteTail`），`:67–72`（`ReadTail`） |

### 2.3 其余消息线顺序（盘点见 §6）

---

## 3. 多分支 / 快照核对（`git show <ref>:<path>`）

【事实】核对 ref：`HEAD`、`main`、`feat/p2-closeout`、`feat/perf-trace-v1`、`feat/vdd-merge-20261212`（`snapshot-20261212` 不存在：无同名 tag、无同名 branch、reflog/dangling 无对应提交）。

【事实】各 ref 的 `Messages.cs` 记录 `Write/Read` 均为：
```
w.I32(X); w.I32(Y); w.U16(Width); w.U16(Height); w.U8(Primary); w.Str(Name);
```
记录内**没有** Hz / ScalePercent / Dpi 的任何写入；各 ref 仅在消息尾部保留 `ScalePercent`（`w.U16(ScalePercent)` + `if (r.Remaining >= 2) ack.ScalePercent = r.U16()`），无 `WriteTail/ReadTail`、无 `Dpi` 字段进记录。

【事实】`Features.cs` 的 `DisplayInfoMessage` 在上述各 ref 同样是 `ActiveMonitor, count, 记录列表`，无并行尾段。

【事实】`git stash list` 为空；`git fsck --no-reflogs` 无 dangling commit；reflog 最近 20 条未出现记录内插 Hz 的中间态。
【结论】【事实】线上旧二进制对应的"记录内 2 字节"中间态**未进入任何 git 快照**，无法从版本库对账，只能以报文事实 + 兼容回退处理。

### 3.1 可反编译的松散 dll 核对

【事实】本机可解包的松散托管 dll（`ilspycmd` 可直接打开）核对结果：

| 产物 | 大小/时间 | MonitorInfo 记录内顺序 | 结论 |
|---|---|---|---|
| `_pkg\test-20261213\Client\LanRemote.Shared.dll` | 88,064 | 前缀 6 字段 + `WriteTail/ReadTail`（新尾段布局） | 【事实】新布局，非线上旧态 |
| `dist\Agent\LanRemote.Shared.dll` | 66,048 / 12-12 14:10 | 前缀 6 字段，无记录内 Hz、无尾段 | 【事实】简单旧布局，**不含**记录内 2 字节 |
| `dist\Client\LanRemote.Shared.dll` | 66,048 / 12-12 14:10 | 同上 | 【事实】同上 |
| `dist\ClientPlain\LanRemote.Shared.dll` | 43,008 / 12-11 15:01 | 同上 | 【事实】同上 |
| `_pkg\test-20261213\Client\LanRemote.Agent.dll` | 292,352 | 构造 `MonitorInfo` 时填 `Hz/ScalePercent/Dpi`（`Monitors.cs:152–161`），序列化顺序随其引用的 Shared.dll（新尾段） | 【事实】发送端填值，不改变线序 |

【推断】这些松散产物都不是产生线上 114 字节报文的中间态；线上旧被控端对应单文件 bundle（见 §4）。

---

## 4. 单文件 bundle 解包尝试记录（未能定 A/B 口径）

【事实】待解包 bundle：
- `_pkg\final\Agent\LanRemote.Agent.exe`（67,881,394 B）
- `_pkg\final\Client\LanRemote.Agent.exe`（9,662,976 B）
- `_pkg\A\Agent\LanRemote.Agent.exe`（67,829,170 B，与 `dist\AgentSingle11` 同尺寸）
- 以及 `dist\AgentSingleV5…V16`、`dist\AgentSingle*`、`dist\ClientPlain\LanRemote.Agent.exe` 等 35–67 MB 单文件包。

【事实】`ilspycmd 8.2.0` 直接打开上述 exe 均抛 `PEFileNotSupportedException: PE file does not contain any managed metadata`（apphost 外层 PE 无托管元数据），与任务预判一致。

【事实】bundle 定位：在 `_pkg\A\Agent\LanRemote.Agent.exe` 末尾扫描到 .NET bundle 签名 `8B 12 02 B9 6A 61 20 38`（偏移 7,982,848），其前 8 字节为 footer 记录的 header 偏移；按 .NET bundle v6 头（major/minor/numFiles/bundleID）解析时，`numFiles` 与条目布局与预期不完全吻合，条目三长整型（Offset/Size/CompressedSize）字段顺序/对齐未能在本轮时间盒内稳定解出；内嵌 dll 是否压缩也未确认。

【未知】内嵌 `LanRemote.Shared.dll` 的 `MonitorInfo.Write` 到底调用 `w.U16(Hz)`（候选 A）还是 `w.U8(Hz); w.U8(flag)`（候选 B），**本轮无法从二进制证实**。
【边界】不在本轮强行写自定义 bundle 解析器；A/B 两种口径都进入兼容方案（§5、§7）。后续若要定论：优先在有源码的机器上找回该中间态工作树，或用 .NET `Microsoft.NET.HostModel.Bundle` 正式解析器按 v6 头格式提取内嵌 Shared.dll 后反编译 `MonitorInfo.Write` 的 IL 调用序。

---

## 5. 多出 2 字节（偏移 28–29 = `3C 00`）裁决

### 5.1 候选 A：Hz U16 LE

【推断】`Hz = U16 LE(3C 00) = 0x003C = 60`，与偏移 13 `Fps=3C=60` 一致；高字节 00 只是 Hz<256 的自然结果。
- 佐证：当前源码 `MonitorInfo.WriteTail` 对 Hz 用的就是 `w.U16(Hz)`（`Messages.cs:48`），中间态很可能先把同一个 U16 Hz 写在记录内、后来才挪到尾段。
- 取口径：`Hz = 读到的 U16`；`ScalePercent/Dpi` 记录内缺失，留 0（消息级 ScalePercent 仍由尾部字段回填）。

### 5.2 候选 B：Hz U8 + 保留 U8

【推断】`Hz = U8(3C)=60`，第二字节 `U8(00)` 为标志位/保留位（未定义语义）。
- 取口径：`Hz = 首字节`；第二字节丢弃（或留作后续保留位字段，不参与显示/门控）；`ScalePercent/Dpi` 留 0。

### 5.3 报文能否区分

【未知】**不能。** `3C 00` 同时满足：U16 LE=60；U8=60 + 标志 00。报文内无第二台显示器交叉校验、无后续字节可反推该字段宽度；除非解出内嵌 dll 或找回源码中间态，否则不做单选。
【事实】两种口径下 `Hz` 取值都为 60，对 R1 显示/门控无差别；差别只在"第二字节是否被读作 Hz 高字节"。兼容方案对 A 按 U16 读、对 B 按首字节读，结果一致（Hz=60），第二字节不丢信息地进入保留位即可。

---

## 6. 其余消息新旧混连风险盘点

评级：**安全** = 定长/首字节分派/尾部追加且有 `Remaining` 兜底，无记录内插段；**风险** = 存在嵌套记录列表、字段可能插在记录中间；**未知** = 定长但无 `Remaining` 兜底，或未在本轮握手链路实测。

| 消息 | 评级 | 依据（事实/推断） |
|---|---|---|
| ChallengeMessage | 安全 | 定长 32 字节（Nonce16+Salt16），无字符串/列表（`Messages.cs:81–97`） |
| HelloMessage | 安全 | 前缀定长，`ClientTicksMs`/`AppVersion` 尾部追加且 `Remaining` 兜底（`Messages.cs:144–145`）；旧控→新被方向由被控端读，多余字节忽略 |
| **HelloAckMessage** | **风险** | 唯一嵌套记录列表之一；记录循环无 `Remaining` 兜底（`Messages.cs:259`）。消息级尾字段均已兜底（`:261–279`） |
| **DisplayInfoMessage** | **风险** | 共用 `MonitorInfo.Read`，同一条记录路径；尾段已兜底（`Features.cs:501–507`） |
| VideoPacketHeader | 安全 | 首字节 Codec 分派分支；H264 分支仅 `U8,U8,U32`；RawBgra 分支再加 `I16,I16,U16,U16`（`Messages.cs:297–325`）。Codec 枚举值 H264=1/RawBgra=2/H265=3 稳定（`Protocol.cs:122–132`） |
| StatsMessage | 未知 | 定长 14 字节 `U16,U32,U32,U32,U16`，无字符串、无 `Remaining` 兜底（`Messages.cs:504–526`）；若旧端尾部多出字段，消息边界由封包长度隔离、不会被读出；但截断旧载荷可能抛异常。本轮握手链路不经此消息 |
| AgentCapabilities（位掩码） | 安全 | U16 位集，新能力位只在高位追加，编号禁复用禁重排（`Features.cs:548–593`）；旧位语义不变 |
| MouseEvent | 安全 | 前缀定长；`Seq/ClientTicksMs/Normalized` 尾部追加，`Remaining>=12/>=1` 兜底（`Messages.cs:378–425`） |
| KeyEvent | 安全 | 前缀定长；`Seq/ClientTicksMs` 尾部追加，`Remaining>=12` 兜底（`Messages.cs:441–473`） |
| ClipboardPayload | 安全 | `U8 version + Blob(U32 长度)`（`Messages.cs:479–492`）；版本字节当前恒 0 |
| ControlMessage | 安全 | `U8 Action` + 可选 `I32 Value`，`Remaining>=4` 兜底（`Features.cs:135–150`） |
| ControlAckMessage | 未知 | `U8 Action, U8 Ok, Str Detail`，无 `Remaining` 兜底（`Features.cs:160–178`）；无嵌套列表，Detail 为尾字符串，插段风险低 |
| GamepadState | 安全 | 定长 12 字节（`Features.cs:213–239`） |
| FileXfer 各消息 | 未知 | 首字节 Op 分派；`ParseListResult` 含 `U16 count + Str/I64/U8 条目列表`（`Features.cs:311–326`），形态与 MonitorInfo 列表类似，但本轮无旧/新错位证据，文件传输不在握手链路 |
| DisplayModeMessage | 安全 | `U16 W, U16 H` + 可选 `U8 Follow`，`payload.Length>=5` 兜底（`Features.cs:527–544`） |
| AudioCtlMessage / AudioFramePacket | 安全 | 固定头 + 长度自校验；`TryDecode` 长度不符返回 false 不抛（`Messages.cs:563–596`, `:599–628`） |
| Discovery Beacon | 安全 | Magic 串 + Version 守卫；`TryParse` 整体 try/catch，格式不对返回 false（`Discovery.cs:68–107`） |

【事实】风险收敛点：两条风险消息都走同一个 `MonitorInfo.Read`，修好记录级回退即可同时覆盖 HelloAck 与 DisplayInfo。

---

## 7. 带回退的双布局解析设计（R1 建议）

### 7.1 两种记录布局

- **布局新（当前源码）**：`I32 X, I32 Y, U16 W, U16 H, U8 Primary, Str Name`。
- **布局旧（线上中间态）**：`I32 X, I32 Y, U16 W, U16 H, U8 Primary, [2 字节记录内 Hz], Str Name`；2 字节口径 A/B 未定（§5）。

### 7.2 `MonitorInfo.Read` 记录级探测回退流程

读完 `X/Y/W/H/Primary`（13 字节）后，当前位置记为 `p`，**先窥探、不推进**：

1. **探测新布局（直读 Name）**
   - 要求 `Remaining >= 2`；窥探 U16 长度 `n`。
   - 校验：`0 <= n <= NameMaxLen`（建议 64，设备名 `\\.\DISPLAYx`/VDD 名均远小于此）；`p + 2 + n <= _span.Length`；`p+2..p+2+n` 全为设备名可打印字符集（字母/数字/`.`/`\`/`-`/`:`/空格，无 NUL 与控制字符）；UTF-8 可正常解码。
   - 全满足 → 推进位置，按新布局读 `Name`；`Hz/ScalePercent/Dpi` 留 0（尾段若有再由 `ReadTail` 回填）。
2. **新布局不满足 → 探测旧布局（吃掉 2 字节）**
   - 要求 `Remaining >= 2 + 2`；窥探偏移 `p+2` 处的 Name 长度 `n2`，同样过 `NameMaxLen`、剩余边界、可打印字符集、UTF-8 解码校验。
   - 全满足 → 先吃掉记录内 2 字节：
     - 候选 A：`Hz = 窥探 U16(p)`；
     - 候选 B：`Hz = 窥探 U8(p)`，第二字节 `p+1` 入保留位（丢弃或存 `ReservedByte`，不参与门控）。
     - 推进 2 字节后读 `Name`；`ScalePercent/Dpi` 留 0。
3. **两种都不满足** → 抛既有 `ProtocolException("消息体长度不足")`（与现有行为一致，不新增吞异常）。

【推断】判定主依据优先级：**剩余边界 > 长度上限 > 可打印字符集/UTF-8 可解码**。报文基线里新布局直读得到长度 60（>64 上限且越界），第一步即失败，回退旧布局读到长度 12、名字 `\.\DISPLAY1` 通过校验。

### 7.3 为什么需要 `SpanReader` 增加只读能力

【事实】`SpanReader` 是 `ref struct`，`Take` 越界即抛（`Protocol.cs:496–505`），当前无 peek/位置复位；探测必须在**不推进位置、不抛异常**的前提下先看长度与字节。建议在 `Protocol.cs` 增加纯只读辅助（不触碰 Win32/Process/UI/Drawing/Net.Sockets）：

- `public int Position => _position;`（只读当前位置）
- `public ReadOnlySpan<byte> Peek(int count)`：边界校验，不推进 `_position`；越界返回空 span 或由调用方先查 `Remaining`。
- `public bool TryPeekStrHeader(out int length, out ReadOnlySpan<byte> bytes)`：窥探 U16 长度 + 名字字节切片，不推进、不抛。
- `public void Seek(int position)` / `public void Restore(int position)`：在 `[0, _span.Length]` 范围内复位位置（仅供回退探测使用，不复用为通用写接口）。
- 可选：`public static bool IsPrintableDeviceName(ReadOnlySpan<byte> utf8)`：设备名字符集 + 控制字符 + UTF-8 可解码校验（纯托管，无 UI 依赖）。

【约束】新增方法只使用 `ReadOnlySpan<byte>`、`BinaryPrimitives`、`Encoding.UTF8`；Shared 保持无 Win32/Process/UI/Drawing/`System.Net.Sockets`（现有 `Protocol.cs` 仅在 catch 子句引用 `SocketException` 类型名，不新增网络调用；`PerfRing.cs` 既有 `System.Diagnostics` using 不扩大）。

### 7.4 回退边界与残留风险

- 【推断】残留歧义：若旧记录内 2 字节恰好编码出一个"长度合法、后续字节又可打印"的假象新布局长度，探测可能误判为新布局。缓解：`NameMaxLen` 收紧到设备名实际范围；消息级 `Message` 长度前缀、`Capabilities` 等固定尾字段可在消息解析层做交叉校验（R1 可后置）。
- 【事实】记录内回退只解决"记录前缀错位 2 字节"；消息级尾段（时钟对齐、显示器并行尾段）仍走既有 `Remaining` 兜底，不改动。
- 【事实】`ClientSession` 收包线程内 `HelloAckMessage.Parse`（`:457`）与 `DisplayInfoMessage.Parse`（`:503`）当前**未**包 try/catch；首次握手路径 `:242–249` 有 catch 记录 hex 后重抛。R1 目标是让已知旧布局不再抛；真正坏报文仍按既有路径上抛，不在本轮扩大吞异常范围。

### 7.5 Hz / ScalePercent / Dpi 取值口径（A/B 统一）

| 字段 | 旧布局记录内 | 旧布局尾段 | 新布局 |
|---|---|---|---|
| Hz | A：U16(p)；B：U8(p)（第二字节入保留位） | 无 → 0 | 前缀内无；尾段 `ReadTail` 回填 |
| ScalePercent | 记录内无 → 0；消息级 `ScalePercent` 尾部字段照常回填 | 无 → 0 | 尾段 `ReadTail` 回填 |
| Dpi | 记录内无 → 0 | 无 → 0 | 尾段 `ReadTail` 回填 |

【事实】基线报文消息级 `ScalePercent=200`（偏移 112–113），与记录内字段无关，回退解析不应覆盖它。

---

## 8. 切片边界（改动落在哪个层）

| 层 | 改动点 | R1 是否要动 |
|---|---|---|
| **Shared** `Protocol.cs` | `SpanReader` 增加 peek/位置复位/可打印名校验只读辅助（§7.3） | 是（必要） |
| **Shared** `Messages.cs` | `MonitorInfo.Read` 双布局探测回退；`Write/WriteTail/ReadTail` 线序不变；`HelloAckMessage` 读写框架不变 | 是（必要） |
| **Shared** `Features.cs` | `DisplayInfoMessage` 无需单独改记录逻辑（共用 `MonitorInfo.Read`，自动获得回退）；尾段兜底保留 | 否（除非探测工具方法需在此侧复用） |
| **Client** | `ClientSession.cs` 两个 Parse 调用点不改协议；异常埋点保留（`:247` 既有 Warn） | 否 |
| **Agent** | 新被控端按新布局发送（前缀 + 尾段）；线上旧被控端本轮不重部署、不回改线序 | 否（R1） |
| 工具/测试 | 仅 `tools/UnitTests/Program.cs` 补用例；不写进 `Program.cs` | 是（测试侧） |

【事实】本轮未修改任何上述源码；§7、§8 为方案，待实施轮落地。

---

## 9. 单测清单（建议加入 `tools/UnitTests/Program.cs`，用例名 + 断言要点）

### 9.1 旧布局（记录内 2 字节，候选 A）
1. `LegacyRecord_2ByteHzU16_ParsesWithoutThrow`
   - 构造：前缀 13 字节 + `U16 Hz=60` + `Str "\\.\DISPLAY1"`；`MonitorInfo.Read` 不抛异常。
   - 断言：`X=0,Y=0,W=2560,H=1600,Primary=true,Name="\\.\DISPLAY1",Hz=60,ScalePercent=0,Dpi=0`。
2. `LegacyHelloAck_2ByteHzU16_NameAndTailFieldsCorrect`
   - 按基线 114 字节布局手工构造（含 Message len=0、Capabilities=0x2BFF、DeviceId GUID、BuildTicks、AppVersion="1.1.11"、PkgPath len=0、PkgSize=0、ScalePercent=200）。
   - 断言：HostName="MENGYAN"、Codec=H265、Fps=60、单台 Name 正确、Hz=60、消息级 ScalePercent=200；时钟对齐块缺省 `HasClockAlignment=false`；尾段缺省三字段 0。
3. `LegacyDisplayInfo_2ByteHzU16_SameFallback`
   - DisplayInfo 旧布局记录（2 字节在中间）；断言 ActiveMonitor、记录几何/名字/Hz 正确，尾段缺省 0。

### 9.2 旧布局（候选 B：Hz U8 + 保留 U8）
4. `LegacyRecord_HzU8_ReservedByte_Dropped`
   - 构造：前缀 + `U8 Hz=60` + `U8 reserved=0` + Name。
   - 断言：Hz=60；第二字节不被读作 Hz 高字节；Scale/Dpi=0；保留位可存 `ReservedByte=0`（若加字段）。
5. `LegacyRecord_HzU8_NonZeroReserved_DoesNotCorruptHz`
   - 保留字节填非 0（如 0x07）；断言 Hz 仍 = 首字节，不被第二字节放大。

### 9.3 新布局往返
6. `NewLayoutRecord_RoundTrip_NameDirectAfterPrimary`
   - `MonitorInfo.Write`/`Read` 往返；断言几何、Primary、Name、Hz/Scale/Dpi 一致。
7. `NewLayoutHelloAck_TwoMonitors_TailIndexAligned`
   - 两台显示器带尾段；断言尾段按索引回填、不串屏（沿用既有 `rtMonitors` 两台用例口径）。
8. `NewLayoutDisplayInfo_RoundTrip_TailFieldsCorrect`
   - DisplayInfo 往返；断言 Hz/Scale/Dpi 一致。

### 9.4 尾段并行段兼容
9. `LegacyAck_TailSegmentStripped_FieldsDefaultZero`
   - 截掉 count×6 尾段模拟旧被控端；断言记录几何保留、三字段缺省 0、不抛异常。
10. `LegacyDisplayInfo_TailSegmentStripped_FieldsDefaultZero`
    - DisplayInfo 截尾段同口径。

### 9.5 坏数据 / 回退判定
11. `Malformed_NameLengthOverflow_FallsBackThenThrows`
    - 记录内 2 字节使直读 Name 长度越界/超上限；断言回退旧布局失败后抛 `ProtocolException`，不在窥探阶段抛越界。
12. `Malformed_NameNonPrintable_Rejected`
    - 名字长度合法但字节含 NUL/控制字符；断言判为不可打印，回退路径处理，不产出乱码 Name。
13. `Malformed_NameUtf8Invalid_Rejected`
    - 非法 UTF-8 序列；断言解码校验失败、不误读。
14. `Malformed_TruncatedRecord_NoThrowFromPeek`
    - 记录前缀被截断；断言 peek 不推进、不抛越界，最终按既有协议异常上抛。

### 9.6 多显示器索引对齐
15. `LegacyHelloAck_TwoLegacyRecords_IndexAlignment`
    - 两台均为旧布局（记录内 2 字节）；断言第 0/1 台 Name、Hz 各自对齐，不串位。
16. `MixedLayout_NotExpected_OrderStable`
    - （防御性）若两台布局被探测判为不同布局，断言记录顺序与 count 一致；当前协议不允许混布局，此例用于固化顺序不漂移。

---

## 10. 本轮未解 / 待办

- 【未知】bundle v6 条目布局未解出，候选 A/B 口径未二进制定论；需后续用正式 bundle 解析器或找回中间态源码确认（§4）。
- 【未知】FileXfer `ParseListResult` 条目列表存在同类嵌套形态，本轮无错位证据，建议下一轮补一条旧/新错位用例固化。
- 【事实】`StatsMessage`、`ControlAckMessage` 无 `Remaining` 兜底，属定长/尾字符串结构；若后续出现旧/新版本混连，需补长度守卫。
- 【事实】本轮未构建、未跑单测、未连真机；上述用例待实施轮在 `tools/UnitTests` 落地后回归（按项目纪律：同一时刻只跑一个构建）。

---

## 附：取证产物位置

- 反编译留存（只读证据，松散 dll）：
  - `docs/closeout/_r1-decomp-test/`（新尾段布局 Shared.dll）
  - `docs/closeout/_r1-decomp-dist1/` `_r1-decomp-dist2/` `_r1-decomp-dist3/`（简单旧布局 Shared.dll）
  - `docs/closeout/_r1-decomp-agentdll/`（发送端 `MonitorInfo` 填值逻辑）
- 既有台账：`C:\Users\Lan\Doubao\chats\2026-12-13\new-chat\紧急握手兼容修复-MonitorInfo尾段-20261213.md`
