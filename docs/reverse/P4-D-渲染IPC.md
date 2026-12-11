# P4-D · 渲染进程 IPC 对标分析（LanRemote ↔ GameViewer `nrd_renderer_ipc.dll`）

> 任务：R15 渲染进程 IPC 对标，对 GameViewer 样本 `bin\nrd_renderer_ipc.dll` 做**只读静态分析**（PE 头 / 导入导出表 / 字符串 / 少量按需反汇编），不动态验证、不修改样本。
> 样本：`D:\ProgramFiles\GameViewer\bin\nrd_renderer_ipc.dll`（185,336 字节）。
> 自研侧只读参考：`src/LanRemote.Agent/Encoding/H264Encoder.cs`、`src/LanRemote.Client/Decoding/H264Decoder.cs`、`src/LanRemote.Client/VideoPipeline.cs`、`src/LanRemote.Client/MainWindow.cs`（`RenderPending`）、`src/LanRemote.Shared/Protocol.cs`、`src/LanRemote.Shared/Messages.cs`。
> 日期：2026-12-12。分析脚本：`docs/reverse/_analyze_nrd_ipc.py`（PE/字符串/UUID 转储）。

## 0. 证据等级与口径

- **确证**：PE 头、导入/导出表、版本资源、字符串簇、二进制 UUID、反汇编中可直接引用的指令与全局地址。
- **机制推断**：由导入面、命名模式、调用约定与反汇编结构推断，未在真机/调试器下验证。
- **未确认**：本轮未反汇编大模块、未跑配对会话，需动态调试或独立进程观察才能定论。
- 约定：VA 基址 `0x180000000`；下文地址除注明“文件偏移”外均为 RVA。导出符号为 MSVC 修饰名（`?name@@YG...`），参数类型由修饰名解码（**确证**），参数名与业务语义为**推断**。

## 1. 样本元信息（确证）

| 项 | 值 | 依据 |
|---|---|---|
| 大小 | 185,336 字节 | 文件头 |
| 架构 | x64（Machine `0x8664`），7 节 | PE FILE_HEADER |
| 时间戳 | `0x6603CF4E` = 2024-03-27 07:48:30 UTC | FILE_HEADER.TimeDateStamp |
| 镜像基址 / 入口 | `0x180000000` / 入口 RVA `0x70D0` | OPTIONAL_HEADER |
| 子系统 | 2（GUI DLL） | Subsystem |
| DllCharacteristics | `0x160`（NX `0x100` + ASLR `0x40` + 高熵 `0x20`） | OPTIONAL_HEADER |
| 节区 | `.text` `0x1000`/vs `0x18C53`；`.rdata` `0x1A000`/vs `0xDE9A`；`.data` `0x28000`/vs `0x1E84`；`.pdata`；`_RDATA`；`.rsrc`；`.reloc` | 节表 |
| 版本资源 | CompanyName `NetEase`；FileDescription `GameViewer IPC`；FileVersion `1.1.4.1`；InternalName `nrd_renderer_ipc`；ProductName `GameViewer`；LegalCopyright `Copyright (C) 2023 NetEase` | `.rsrc` VS_VERSIONINFO（CompanyName 条目文件偏移约 `0x29BB6`） |
| PDB 路径 | `C:\Users\ouzhijie\Documents\nemu-graphics\build\Release_x64\nrd_renderer_ipc.pdb` | `.rdata` 文件偏移 `0x24534` |
| 依赖 DLL | 仅 **RPCRT4.dll（18 条）**、**KERNEL32.dll（80 条）**；无 WS2_32、无命名管道专用库、无内存映射/邮箱槽 API | 导入表 |
| 签名线索 | `.rsrc` 内含 DigiCert 时间戳签发者串（`DigiCert Trusted G4 TimeStamping RSA4096 SHA256 2025 CA1`） | `.rsrc` 字符串 |

> 对照既有概览 `GameViewer_全模块分析.md` 第 21 行：`nrd_renderer_ipc.dll` 0.2 MB，定位“渲染进程与主进程 IPC”，原报告注记“具体协议未展开”；本轮补到协议层。

## 2. 导出面与签名表（确证：序号/RVA/修饰名；参数类型：修饰名解码）

| # | Ord | RVA | 修饰名 | 解码后签名（推断参数名） |
|---|---|---|---|---|
| 1 | 1 | `0x3FB0` | `?nrd_input_send_event@@YAHHPEBDH@Z` | `int nrd_input_send_event(int handle, const unsigned char* payload, int len)` |
| 2 | 2 | `0x3E30` | `?nrd_input_send_text@@YAHHPEBD@Z` | `int nrd_input_send_text(int handle, const unsigned char* text)`（IME 文本） |
| 3 | 3 | `0x31F0` | `?nrd_ipc_connect@@YAHH@Z` | `int nrd_ipc_connect(int handle)` |
| 4 | 4 | `0x2E00` | `?nrd_ipc_create@@YAHPEBD@Z` | `int nrd_ipc_create(const char* name)` |
| 5 | 5 | `0x3550` | `?nrd_ipc_destroy@@YAXH@Z` | `void nrd_ipc_destroy(int handle)` |
| 6 | 6 | `0x4220` | `?nrd_ipc_send_streamer_data@@YAHHHPEAXH@Z` | `int nrd_ipc_send_streamer_data(int handle, int type, void* data, int len)` |
| 7 | 7 | `0x4330` | `?nrd_ipc_server_destroy@@YAXXZ` | `void nrd_ipc_server_destroy(void)` |
| 8 | 8 | `0x4090` | `?nrd_screenshot@@YAHHHH@Z` | `int nrd_screenshot(int handle, int w, int h, int arg4)` |
| 9 | 9 | `0x3760` | `?nrd_set_callback@@YAXUnrd_callback@@@Z` | `void nrd_set_callback(nrd_callback cb)` |
| 10 | 10 | `0x3CF0` | `?nrd_system_operate@@YAHHPEBD0@Z` | `int nrd_system_operate(int handle, const char* a, const char* b)` |

返回码线索（反汇编常量，**机制推断**）：`-1` 句柄/查找失败；`-2` RPC 调用失败；`-3` 名称为空/尺寸越界；`-5` 数据为空。

---

## 3. 问题一：通道建立 —— 对象生命周期、通道类型、回调注册

### 3.1 通道类型：MS-RPC / DCE RPC，传输为 `ncalrpc`（本地 LRPC）（**确证**）

**导入面（RPCRT4.dll，18 条，客户端与服务端两半并存）：**

- 客户端桩：`NdrClientCall3`（IAT RVA `0x1A300`）、`RpcBindingFromStringBindingA`（`0x1A2C0`）、`RpcBindingFree`（`0x1A2A8`）、`RpcBindingToStringBindingA`（`0x1A2B0`）、`RpcStringBindingComposeA`（`0x1A2E0`）、`RpcStringFreeA`（`0x1A2F0`）、`RpcExceptionFilter`（`0x1A2E8`）。
- 服务端桩：`RpcServerRegisterIf2`（`0x1A310`）、`RpcServerListen`（`0x1A2B8`）、`RpcServerUseProtseqEpA`（`0x1A298`）、`RpcServerInqBindings`（`0x1A290`）、`RpcEpRegisterA`（`0x1A2C8`）、`RpcEpUnregister`（`0x1A2A0`）、`RpcMgmtStopServerListening`（`0x1A288`）、`RpcServerUnregisterIf`（`0x1A2D8`）、`RpcBindingVectorFree`（`0x1A2F8`）、`NdrServerCall2`（`0x1A308`）、`NdrServerCallAll`（`0x1A2D0`）。

**协议序列与 UUID（字符串簇 / 二进制块，**确证**）：**

| 角色 | 值 | 位置 |
|---|---|---|
| 协议序列 | `ncalrpc` | `.rdata` 文件偏移 `0x23748`；客户端绑定 `0x19E0`、服务端 `0x2228` 两处引用 |
| 绑定对象 UUID（ObjUuid，字符串） | `4F867F27-7292-4FE3-A424-CF166FCFC326` | `.rdata` 文件偏移 `0x23750`；二进制 LE 块在文件偏移 `0x23174`（RVA `0x23F74`） |
| 注册接口 IID（二进制，LE） | `678B7CFF-D383-4537-B187-9F971CF8EF7C` | RPC 接口块 `0x22680`+`0x04` |
| NDR 传输语法（二进制，LE，DCE 标准值） | `8A885D04-1CEB-11C9-9FE8-08002B104860` | 接口块 `0x22698` |
| 第二接口 IID（二进制，LE，出现 4 次） | `71710533-BEBA-4937-8319-B5DBEF9CCC36` | RVA `0x22710` / `0x22980` / `0x231B0` / `0x24460` |

**排除项（**确证**）：**

- 导入表中**没有** `CreateFileMappingW`/`CreateMailslotW`/`ConnectNamedPipe`/`CreateNamedPipe*`；KERNEL32 的 `CreateFileW`/`WriteFile`/`FindFirstFileExW` 等属于 CRT 与日志/文件路径辅助，不构成管道或共享内存通道。
- 无 WS2_32/网络导入；`ncalrpc` 是内核本地 RPC（LRPC），不走 TCP/命名管道。

> 机制推断：`ncalrpc` 端点名来自 `nrd_ipc_create(name)` 传入的实例名（绑定名串 `!!client`、`!!nrdclient`，文件偏移 `0x23710`/`0x23720`；日志串 `Successfully prepared renderer rpc client...` `0x237D8`、`Successfully prepared shell rpc client...` `0x23808`）。即同一 DLL 内存在 **renderer client** 与 **shell client** 两条 LRPC 绑定。

### 3.2 对象生命周期（**确证**反汇编 + **机制推断**语义）

全局对象（`.data`，RVA）：

| 全局 | 推断角色 |
|---|---|
| `0x29E08` | 临界区 / 锁（`InitializeCriticalSectionAndSpinCount` 包裹） |
| `0x29E10` | 链表头 A |
| `0x29E20` | 服务端绑定链表（teardown 遍历） |
| `0x29E30` | 句柄/名称 → 上下文 的 `std::map` |
| `0x29E40` | 句柄自增计数器（dword） |
| `0x29E48`/`0x29E50`/`0x29E58`/`0x29E60` | 回调槽 0/1/2/3（见 §5.2） |
| `0x29E68` | `RpcServerRegisterIf2` 返回状态 |
| `0x29E6C` | 接口是否已注册标志 |

- **`nrd_ipc_create(name)`（`0x2E00`）**：
  1. 空指针 → 返回 `-0x1A`（日志 `name is nullptr, failed...`，文件偏移 `0x23AA0`）；空串 → `-0x15`（`Empty name, failed...` `0x23AC0`）。
  2. 持锁在 `0x29E30`  map 中按名称查找；命中则直接返回已存的 int 句柄（节点 `+0x20` 字段）。
  3. 未命中：分配 `0x30` 字节上下文（堆分配 `0x69C0`），写入名称 std::string 与链表节点，插入 map；句柄取 `0x29E40` 自增计数器值。日志 `nrd rpc start %s`（`0x23AD8`）。
- **`nrd_ipc_connect(handle)`（`0x31F0`）**：按句柄查 map；查不到 → `-1`（`can not find %d rpc connection` `0x23A80`）。上下文未起服务时先起服务（内部 `0x19E0` 绑客户端、`0x2100` 起服务端）；随后经通用 RPC 调用（`0x10D0`，opnum `0x19`）发送方法名串 `"nrd"` + `"open"`（`0x23B54`/`0x23B58`；日志 `rpc connect %d` `0x23B60`、`rpc call failed when connect renderer` `0x23B70`）。失败 → `-2`。
- **`nrd_ipc_destroy(handle)`（`0x3550`）**：先经通用 RPC 发送 `"nrd"` + `"close"`（`0x23B98`；日志 `rpc call close nrd failed` `0x23BA0`）；再从 map 摘节点、释放 `0x30` 上下文。
- **`nrd_ipc_server_destroy()`（`0x4330`）**：遍历 map 逐个 `destroy`；再遍历 `0x29E20` 绑定链表：`RpcMgmtStopServerListening` → `RpcEpUnregister` → `RpcServerUnregisterIf`（`0x1A2D8`）→ `RpcBindingVectorFree`（`0x1A2F8`），日志 `nrd server unregisterif %d`（`0x23D28`）。

> 生命周期判定：句柄是**整数 ID**，上下文按名称注册在进程内 map；create 建上下文、connect 建/激活 LRPC 绑定、destroy 发 close 并回收、`server_destroy` 做进程级反注册。上下文结构 `0x30` 字节内字段偏移见 §4.1（**机制推断**）。

### 3.3 回调注册 `nrd_set_callback`（**确证**结构，**推断**签名）

- 函数体 `0x3760`：两条 `movups` 把入参结构前 16 字节拷到 `0x29E48`、后 16 字节拷到 `0x29E58`。
- 即 `struct nrd_callback` = **32 字节 = 4 个原生函数指针**，原样扁平拷贝到可写全局；未见逐槽空指针校验、未见上下文指针随同注册。

## 4. 问题二：消息分桶与方向

### 4.1 导出 API 分桶（**确证**分桶依据：导出名 + 调用桩 + 参数字段反汇编）

| 桶 | 导出 | 调用桩 / opnum | 载荷形态 | 方向（**机制推断**） |
|---|---|---|---|---|
| 流媒体数据 | `nrd_ipc_send_streamer_data(handle, type, data, len)` `0x4220` | `NdrClientCall3`，opnum `0x14`（`type==1` 时；`type!=1` 直接返回 0，不发送） | `data` 指向**定长描述结构**：`+0` dword、`+4` dword、`+8` qword(指针)、`+0x10` byte、`+0x18` qword、`+0x20` dword；`len` 为第 4 参数 | 宿主 → 对端（outbound client 桩） |
| 输入事件 | `nrd_input_send_event(handle, payload, len)` `0x3FB0` | 内部助手 `0x2CD0` 取上下文后走 RPC；日志 `rpc call error when send input event %d`（`0x23C90`） | 裸二进制缓冲区 + 长度 | 控制侧 → 被控侧（outbound） |
| 输入文本（IME） | `nrd_input_send_text(handle, text)` `0x3E30` | 通用调用 `0x10D0`，opnum `0x19`；组两条 std::string：子类型 `"ime"`（`0x23C64`）+ 文本 | 字符串对 | 控制侧 → 被控侧（outbound） |
| 截图 | `nrd_screenshot(handle, w, h, arg4)` `0x4090` | `NdrClientCall3` opnum `0x13`；本地分配 `w*h*4` 字节缓冲（`imul` 后 `shl 2`）作为 out 参数回填；成功后回调槽 1 上交 | BGRA 类 4 BPP 位图 + 宽高 | 请求方 → 对端取屏；结果经回调回本侧 |
| 系统操作 | `nrd_system_operate(handle, a, b)` `0x3CF0` | 通用调用 `0x10D0`，opnum `0x19`；两条 std::string（动作名 + 参数） | 字符串对 | 控制侧 → 被控侧（outbound） |
| 连接管理 | `connect` / `destroy` / `server_destroy` | `"open"` / `"close"` 方法名 + `nrd` 实例名 | 字符串 | 双向生命周期 |
| 入站消息 | 无导出，走服务端桩 `NdrServerCall2/All` → 回调槽 0/2/3 | 服务端分发 thunk 在 `0x670D`（`NdrServerCallAll`）、`0x6713`（`NdrServerCall2`） | NDR 反序列化结构/字符串 | 对端 → 本 DLL 宿主（inbound） |

### 4.2 方向判读（**机制推断**，**未确认**放置进程）

- 导出的 `send_*`/`connect`/`screenshot`/`system_operate` 都是 **client 桩包装**：内部最终落到 `NdrClientCall3`（`0x1A300`），即本侧主动发起 LRPC 调用。
- 同一 DLL 又调 `RpcServerRegisterIf2`/`RpcServerListen` 起 **LRPC 服务端**，入站请求由 `NdrServerCall2/All` 分发后写回回调表。
- 日志串 `unknown handle %p just skip audio data`（`0x23BF0`）、`unknown handle callback skip this message %s %s`（`0x23BC0`）表明入站侧按句柄路由**音频数据**与**普通消息**；句柄不认识就跳过。音频不在导出面里，走回调通道。
- 本 DLL 究竟被加载进主进程（`GameViewer.exe`）还是独立渲染子进程、哪一端起服务端，静态切片无法判定 → **未确认**（见 §7）。

## 5. 问题三：序列化与回调模型

### 5.1 序列化：MIDL/NDR，定长结构 + std::string；未见 protobuf/JSON（**确证**）

- **RPC 桩**：客户端 `NdrClientCall3`、服务端 `NdrServerCall2/All`，接口块带标准 NDR 传输语法 UUID `8A885D04-...`（见 §3.1）——是 MIDL 生成的 DCE/RPC 桩， marshaling 由 RPCRT4 NDR 引擎完成。
- **载荷类型**：
  - 定长 C 描述结构（`send_streamer_data` 的 6 字段结构；截图 `w/h/4BPP` 缓冲 out 参数）。
  - C++ `std::string` 跨 RPC 传递（SSO 容量 `0xF`=15 反复出现；`open`/`close`/`nrd`/`ime` 方法名与参数字符串）。
- **无序列化框架痕迹**：全样本字符串扫描**未见** `protobuf`/`json`/`JSON`/`MessagePack`/`msgpack` 标识串；消息区分靠 **RPC opnum**（`0x13` 截图、`0x14` 流媒体、`0x19` 通用 invoke）+ 方法名字符串（`open`/`close`/`ime`/`nrd`），不是自描述协议。
- **大帧通道线索（**机制推断**）**：`send_streamer_data` 的结构里带指针字段 `+8` 与 `+0x18`、长度字段 `+0x20`；是否经 LRPC 内联传整帧、还是结构只传描述/共享句柄，静态未拆出 NDR 布局 → **未确认**。
- 客户端桩描述符块：`0x23530`（`NdrClientCall3` 第一参数）；服务端接口块：`0x22680`。

### 5.2 回调模型：4 槽原生函数指针表（**确证**拷贝/调用点；**推断**槽位语义）

`nrd_callback` 32 字节，槽位与已观测调用点：

| 槽 | 全局 RVA | 调用点 RVA | 观测到的寄存器传参（**机制推断**） | 推断用途 |
|---|---|---|---|---|
| 0 | `0x29E48` | `0x3B3B` | `ecx`=int 句柄；`rdx`=串；`r8`=串 | 连接/状态类通知（入站 open/close 回执类） |
| 1 | `0x29E50` | `0x4191` | `ecx`=句柄；`edx`=w；`r8d`=h；`r9d`=尺寸；栈上=缓冲指针 | 截图结果回填（`nrd_screenshot` 成功后调用） |
| 2 | `0x29E58` | `0x204C`、`0x2905`、`0x2AAF`、`0x38B6`、`0x53ED`、`0x5550`、`0x56B1`、`0x581E`、`0x597D`、`0x5AE0`（10 处，多在 `0x5xxx` 服务端过程区） | 典型 `ecx=1`；`rdx`=串；`r8d`=int | 入站通用消息 / 帧 / 音频数据主回调 |
| 3 | `0x29E60` | `0x3CCB` | `ecx`=句柄；`edx`=0；`r8`=指针；`r9d=0x18`(24)；栈上另带 dword/指针 | 入站裸数据通道（音频/结构，24 字节描述） |

**线程模型线索（**机制推断**）：**

- 服务端请求由 RPCRT4 线程池分发（`RpcServerListen`），回调大概率在 RPC 分发线程上被直接调用；导出面未见独立工作线程/事件泵包装。
- map 访问由 `0x29E08` 临界区串行化；导入表另有 SRWLock、TLS/FLS（CRT 与库内自用）。
- 回调是否要求宿主把消息 marshal 回 UI 线程，静态未见跳转 → **未确认**。

## 6. 问题四：渲染进程边界与自研对照

### 6.1 该 DLL 在 GameViewer 体系中的桥接角色（**机制推断**为主）

- 命名/版本资源/PDB：`nrd_renderer_ipc`、FileDescription `GameViewer IPC`、PDB 位于 `nemu-graphics` 工程；与既有概览“渲染进程与主进程 IPC”一致。
- 结构上是**双角色桥**：一侧起 LRPC 服务端接收推流/音频/消息，一侧持多条 LRPC 客户端绑定（renderer / shell）向对端发输入、操作、截图请求。
- 业务分层上，它不做编解码：样本内无编解码/图形 API 导入（无 D3D/FFmpeg/webrtc 符号串），只做**进程间消息/描述结构搬运**；音视频编码在 `streamer.dll`，解码渲染在主进程/渲染子进程侧（大模块按本轮约束**未反汇编**）。

### 6.2 与 LanRemote 自研通道对照（只读参考；不评判缩放/分辨率结论）

| 对照点 | GameViewer `nrd_renderer_ipc.dll` | LanRemote 自研（源码可读） |
|---|---|---|
| 传输通道 | MS-RPC over `ncalrpc`（LRPC 内核本地通道）；双 client/server 角色，renderer/shell 两条绑定 | `FramedConnection` 单一双向 `Stream`（TCP/本地流），AES-CTR 加密（`Protocol.cs:193`、`AesCtr` `:324`） |
| 消息分帧/分桶 | RPC opnum（`0x13`/`0x14`/`0x19`）+ 方法名字符串；MIDL/NDR 定长结构 | `MessageType` 字节枚举（`Protocol.cs:35-111`：Video `0x10`、InputMouse `0x20`、InputKey `0x21`、Control `0x34` 等）+ 手写 `SpanWriter/Reader` 定长头 |
| 视频载荷 | 流媒体走 `send_streamer_data` 描述结构（指针+长度+类型）；编解码不在本 DLL | H.264/H.265 Annex-B 包 + 6 字节头（codec/flags/pts，`Messages.cs:261-272`）；RawBgra 14 字节头；编码 `H264Encoder.cs`（ffmpeg 子进程 NVENC/QSV/AMF/x264 兜底），解码 `H264Decoder.cs`（ffmpeg low_delay） |
| 输入载荷 | `send_event` 裸缓冲+长度；`send_text` 走 `ime` 子类型字符串对 | `MouseEvent`/`KeyEvent` 定长结构 + 序号/时间戳回执（`Messages.cs:287-367`） |
| 截图 | 本地分配 `w*h*4` BGRA 缓冲，RPC out 参数回填后回调槽 1 | 自研侧无对等独立截图 IPC 导出；画面帧经 `VideoPipeline.OnFrame(bgra,len,x,y,w,h,pts)` 上交（`VideoPipeline.cs:13`） |
| 结果回交 | 4 槽函数指针表，RPC 线程直调 | `OnFrame` 回调入 `_pendingFrames` 队列；UI 线程 `CompositionTarget.Rendering` 节拍里 `RenderPending` 逐帧 `WritePixels`（`MainWindow.cs:2533`、`:2556-2587`） |
| 会话句柄 | 整数句柄 + 名称→上下文 map，临界区保护；create/connect/destroy/server_destroy 生命周期 | 会话对象 `ClientSession`/`AgentSession`，未见对等“按名创建多 IPC 实例”的 map 层 |

> 边界提示：自研的编码/解码/渲染排队在 `Agent`/`Client` 进程内完成，跨进程只传码流与输入事件；GV 把“渲染进程 ↔ 主进程”的桥单独抽成一个 RPC DLL。本轮只对照通道与消息模型，不对自研缩放、分辨率、4:4:4 等边界内结论打分。

## 7. 静态待验清单（需真机配对会话 / 调试器 / 独立渲染进程）

1. **加载进程与角色摆放**：本 DLL 被 `GameViewer.exe` 还是独立渲染子进程加载；哪一端注册 LRPC 服务端、哪一端是 client。需进程模块枚举 + 断点 `RpcServerRegisterIf2`/`RpcBindingFromStringBindingA` 确认。
2. **`nrd_callback` 四槽精确签名**：参数类型、缓冲所有权（谁释放）、字符串是否拷贝、是否带上下文指针；需头文件/源码或动态调用观察。
3. **`send_streamer_data` 描述结构字段语义**：`+0/+4/+8/+0x10/+0x18/+0x20` 各是宽/高/pts/标志/缓冲/长度中的哪几个；`type` 取值表（`type==1` 已见，其余类型未触发）。
4. **第二接口 IID `71710533-BEBA-4937-8319-B5DBEF9CCC36`** 对应哪组方法、opnum 表完整集合（本轮只见到 `0x13`/`0x14`/`0x19`）。
5. **大帧传输方式**：视频/音频大缓冲是 LRPC 内联 marshaling，还是只传描述符 + 另一通道（共享内存/文件映射）搬运；样本内未见映射 API，倾向内联，但未拆 NDR 布局，不下结论。
6. **LRPC 端点名格式**：`RpcServerUseProtseqEpA` 的端点串是实例名派生还是固定常量；`!!client`/`!!nrdclient` 的拼接规则。
7. **回调线程归属与线程切换**：回调是否在 RPC 线程直调宿主 UI，还是 DLL 内有转发；本轮未见工作线程。
8. **未反汇编大模块的耦合**（按本轮约束仅列清单）：`streamer.dll`(20MB)、`nemu-api.dll`(10.5MB)、`remote-nemu-api.dll`(4.9MB)、`GameViewerServer.exe`(34MB) 与本 DLL 的对接点、音频帧是否经本 DLL、模拟器通道是否复用本 IPC，均未展开。

## 8. 附录：关键证据索引

### 8.1 导出 / 内部函数 RVA

| 符号 | RVA |
|---|---|
| `nrd_input_send_event` | `0x3FB0` |
| `nrd_input_send_text` | `0x3E30` |
| `nrd_ipc_connect` | `0x31F0` |
| `nrd_ipc_create` | `0x2E00` |
| `nrd_ipc_destroy` | `0x3550` |
| `nrd_ipc_send_streamer_data` | `0x4220` |
| `nrd_ipc_server_destroy` | `0x4330` |
| `nrd_screenshot` | `0x4090` |
| `nrd_set_callback` | `0x3760` |
| `nrd_system_operate` | `0x3CF0` |
| 通用 RPC invoke（`NdrClientCall3` opnum `0x19`） | `0x10D0` |
| 句柄→上下文查找 | `0x2BA0` / `0x2CD0` |
| 客户端绑定建立 | `0x19E0` |
| 服务端启动 | `0x2100` |
| 服务端 teardown | `0x1EE0` |
| 服务端分发 thunk | `0x670D` / `0x6713` |

### 8.2 关键字符串（文件偏移）

| 偏移 | 串 |
|---|---|
| `0x23710` | `!!client` |
| `0x23720` | `!!nrdclient` |
| `0x23748` | `ncalrpc` |
| `0x23750` | `4F867F27-7292-4FE3-A424-CF166FCFC326` |
| `0x237D8` | `Successfully prepared renderer rpc client...` |
| `0x23808` | `Successfully prepared shell rpc client...` |
| `0x23870` | `Can not register rpc server.. error code %x` |
| `0x239E0` | `Successfully start rpc server..` |
| `0x23A58` | `found new idl handle %s %d on callback` |
| `0x23B54`/`0x23B58` | `nrd` / `open` |
| `0x23B98` | `close` |
| `0x23BC0` | `unknown handle callback skip this message %s %s` |
| `0x23BF0` | `unknown handle %p just skip audio data` |
| `0x23C64` | `ime` |
| `0x23C90` | `rpc call error when send input event %d` |
| `0x23CB8` | `failed to take screenshot` |
| `0x23D28` | `nrd server unregisterif %d` |
| `0x24534` | PDB 路径（`nemu-graphics\...\nrd_renderer_ipc.pdb`） |

### 8.3 复现方式

- 只读解析：`python docs/reverse/_analyze_nrd_ipc.py`（样本路径写死，不写回样本目录）。
- 本轮补充反汇编/全局转储脚本位于 agent 工作区临时目录，未落入样本目录；如需归档可按需复制到 `docs/reverse/`。
