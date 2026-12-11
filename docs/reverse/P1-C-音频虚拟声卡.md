# P1-C · 虚拟音频声卡对标报告（LanRemote ↔ GameViewer `nevaudio`）

> 任务：对 GameViewer 样本做**只读静态分析**，产出虚拟音频声卡（R5）对标结论。
> 对标对象：
> - `D:\ProgramFiles\GameViewer\bin\drivers\nevaudio\nevaudio.sys`（157,936 B，portcls 声卡驱动）
> - `D:\ProgramFiles\GameViewer\bin\drivers\nevaudio\nevaudio.inf`（13,732 B）/ `nevaudio.cat`（14,029 B）
> - `D:\ProgramFiles\GameViewer\bin\Nevaudiosdk.dll`（1,707,000 B，用户态封装）
> 既有引用：`C:\Users\Lan\Doubao\chats\2026-12-10\new-chat-2\GameViewer_全模块分析.md`（下称"概览"）。
> 自研侧：`src\LanRemote.Agent\SystemTools\AudioControl.cs`（CoreAudio 静音控制）。
> 日期：2026-12-12　范围：仅虚拟声卡/回环/麦克风策略通道；大体积可执行文件按禁令不反汇编。

## 0. 证据口径与只读声明

- **确证**：PE 头 / 导入导出表 / INF / CAT / 二进制字符串可直接引用。
- **机制推断**：由实现结构、标准 SDK 模式推断，未动态验证。
- **未确认**：缺样本、未真机加载、未解析二进制描述符或未反汇编，本轮不下结论。
- 样本目录全程只读：未修改、未删除、未重命名任何样本文件；未绕过验签/ACL；未提取账号/设备/会话数据；未改动自研代码；未执行 git 提交。
- 本轮工具：`D:\ProgramFiles\miniconda3\python.exe` + `pefile 2024.8.26`；未使用反汇编器。

## 1. 样本基本事实（确证）

| 项 | `nevaudio.sys` | `Nevaudiosdk.dll` |
|---|---|---|
| PE 机器类型 | PE64 (`0x8664`) | PE64 (`0x8664`) |
| Subsystem | 1（Native 内核） | 2（Windows GUI） |
| ImageBase | `0x140000000` | `0x180000000` |
| 导出目录 | **无**（纯驱动入口，无导出函数） | 5 个**仅序号**导出（见 §5） |
| 版本资源 | FileDescription / ProductName：`NetEase Virtual Audio Adapter`；FileVersion `1.0.0.1`；InternalName / OriginalFilename `nevaudio.sys`；Copyright `2026` | FileDescription：`NetEase Virtual Audio Interface Wrapper`；ProductName：`NetEase Virtual Audio Adapter`；FileVersion `1.0.0.1`；InternalName `Nevaudiosdk.dll` |
| PDB 路径（ASCII 串） | `D:\nework\WorkSource\NE.VirtualAudioCard\Src\Output\Nevaudio.pdb`（sys off `0x10798`） | `D:\nework\WorkSource\NE.VirtualAudioCard\Src\Output\Nevaudiosdk.pdb`（dll off `0x1732e8`） |
| 节区 | `.text/.rdata/.data/.pdata/PAGE/INIT/.rsrc/.reloc` | `.text/.rdata/.data/.pdata/.fptable/.rsrc/.reloc` |

- INF：`Class=MEDIA`，`ClassGUID={4d36e96c-e325-11ce-bfc1-08002be10318}`（INF L3-4）；`Provider="NetEase"`；`DriverVer = 09/02/2026,20.5.4.811`（L6）；`PnpLockDown=1`（L8）；HW ID `NEVirtualDevice\nevaudio`（L29）。
- 服务：`ServiceType=1`，`StartType=3`（按需），`ErrorControl=1`，`ServiceBinary=%13%\nevaudio.sys`（INF L107-114）。
- 设备 ACL（INF L121）：`D:P(A;;GA;;;SY)(A;;GRGWGX;;;BA)(A;;GRGWGX;;;WD)(A;;GRGWGX;;;RC)`——除 SYSTEM/管理员外，**Everyone(WD) 与 Restricted(RC) 也授予读/写/执行**，明显宽松于同包 `uuycinput.inf` 的仅 SYSTEM/BA（概览 §4 L86）。`DeviceType=0x1D`（INF L120）。

---

## 2. 五问结论

### Q1. 端口类实例化与 pin 布局

**结论：确证为 portcls（MSVAD 系）WDM 适配器驱动；INF 层注册 4 个 KS 子设备（1 渲染 wave + 1 采集 wave，各配 1 个 topology 过滤器）；wave pin 内的描述符细节（pin 数/采样率/声道）未确认。**

#### 2.1 框架归属（确证）

- INF `[NEVAUDIO_SA.NT]`：`Include=ks.inf,wdmaudio.inf`；`Needs=KS.Registration, WDMAUDIO.Registration`（INF L88-89）；`SubClasses=,"wave,midi,mixer"`（L46）；`AssociatedFilters=,"wdmaud,swmidi,redbook"`（L38）。
- `portcls.sys` 导入 9 条（sys 导入表），为 portcls 适配器/迷你端口的标准集合：
  `PcInitializeAdapterDriver`、`PcAddAdapterDevice`、`PcRegisterSubdevice`、`PcRegisterPhysicalConnection`、`PcNewPort`、`PcNewMiniport`、`PcRegisterAdapterPowerManagement`、`PcDispatchIrp`、`PcGetPhysicalDeviceObject`。
- 另有 `WDFLDR.SYS` 5 条导入（`WdfVersionBind`/`WdfVersionBindClass`/`WdfLdrQueryInterface`/`WdfVersionUnbind`/`WdfVersionUnbindClass`）；INF `KmdfLibraryVersion=1.15`（L123-126）。**机制推断**：核心仍是 portcls 适配器驱动，WDF 绑定为辅助/兼容层，不是 KMDF 音频栈。
- 其余内核导入：`ntoskrnl.exe` 53 条（MDL 锁定/映射、注册表、文件、定时器、进程映像名、事件等）；`ksecdd.sys` 10 条（验签，见 §2.4）；`HAL.dll` 1 条；`WppRecorder.sys` 4 条（WPP 跟踪）。

#### 2.2 子设备 / pin 布局（INF 层确证，驱动描述符未解析）

INF `[NEVAUDIO_SA.NT.Interfaces]`（L93-104）注册 4 组设备接口：

| 子设备 KSNAME | 端点友好名（EN / 简中） | 注册类别 | 角色 |
|---|---|---|---|
| `NeWaveSpeaker`（INF L129） | `UUYC Virtual Speakers` / `UU远程虚拟扬声器`（L148/L174） | `KSCATEGORY_AUDIO`、`KSCATEGORY_RENDER`、`KSCATEGORY_REALTIME`（L94-96） | **渲染 wave 流** |
| `NeTopologySpeaker`（L130） | `UUYC Speaker Topology` / `UU远程虚拟扬声器拓扑`（L149/L175） | `KSCATEGORY_AUDIO`、`KSCATEGORY_TOPOLOGY`（L97-98） | 扬声器拓扑过滤器 |
| `NeWaveMicArray1`（L131） | `UUYC Virtual Microphone Array (Front)` / `UU远程虚拟麦克风阵列（前置）`（L150/L176） | `KSCATEGORY_AUDIO`、`KSCATEGORY_REALTIME`、`KSCATEGORY_CAPTURE`（L100-102） | **采集 wave 流** |
| `NeTopologyMicArray1`（L132） | `UUYC Microphone Array Topology (Front)` / `UU远程麦克风阵列拓扑（前置）`（L151/L177） | `KSCATEGORY_AUDIO`、`KSCATEGORY_TOPOLOGY`（L103-104） | 麦克风拓扑过滤器 |

- 4 个子设备名同时以 UTF-16 出现在 sys `.rdata`：`NeTopologySpeaker` off `0xe510`、`NeWaveSpeaker` `0xe538`、`NeTopologyMicArray` `0xe558`、`NeWaveMicArray` `0xe580`。
- 拓扑端点属性（INF L67-68 / L84-85）：`PKEY_AudioEndpoint_Association = KSNODETYPE_ANY`；`PKEY_AudioEndpoint_Supports_EventDriven_Mode = 1`（事件驱动模式）。
- 麦克风阵列自定义名 GUID `{80F2AF77-1C6C-4837-ABB5-3AA680D503B0}`（INF L143/L169；sys 二进制 GUID off `0xe240`）；`KSCATEGORY_AUDIO` GUID 二进制位于 sys off `0xe260`。
- **机制推断**：该布局对应微软 MSVAD dual-stream 样本（render wave + capture wave，各挂 topology），`PcRegisterPhysicalConnection` 用于在 wave 子设备与 topology 子设备间注册物理连接。
- **未确认**：每个 wave 过滤器内部 pin 数量/方向/类别（本轮未解析 KS 过滤器/pin 描述符二进制表）；采样率、位深、声道数——sys 内未检出 `48000`/`44100`/`Stereo`/`Mono` 等格式字符串（格式以二进制 `KSFORMAT` 描述符存放）。
- 私有 GUID `{1bc93793-694f-48fe-9372-81e2b05556fd}`（sys off `0x22662`，旁注 ASCII 标签 `SAMPLE_IDENTIFIER`）：用途未确认（疑似 KS 属性集/样本标识）。

### Q2. 软件回环路径

**结论：驱动层是标准虚拟声卡，未见驱动内混音/回环旁路；远端音频的回环落点在用户态/编解码侧，具体写入方与 spk→mic 回灌逻辑未确认。**

#### 2.2 已见事实（确证）

- 渲染端点 `UUYC Virtual Speakers`、采集端点 `UUYC Virtual Microphone Array (Front)` 两套独立端点（INF L148-151）。
- sys 二进制内**未检出** `loopback`/`mute`/`mix`/`Exclusive` 等串，也未见第二渲染 pin 或回环旁路的字符串线索；`PcRegisterPhysicalConnection` 仅用于 wave↔topology 内部连接注册。
- 用户态 DLL 侧策略/格式线索（DLL 字符串）：
  - `mic+spk`（ASCII off `0x161e60`）、`speaker`（`0x162000`）、`microphone`（UTF-16 `0x161568`）、`capture`/`render`（UTF-16 `0x161430`/`0x161440`）。
  - 格式协商标签：`Microphone App fmt`、`Microphone Driver fmt`、`Speaker App fmt`、`Speaker Driver fmt`（ASCII `0x162040`–`0x162080`）。
  - 端点状态：`EndpointsActive`、`EndpointDisabled`、`EndpointNotPresent`（ASCII `0x161c60`/`0x161cb8`/`0x161cd0`）。

#### 2.3 机制推断与未确认

- **机制推断**：远端音频回环到本机播放的主路径为——WebRTC/编解码解码后的 PCM，经 WASAPI/KS 写入虚拟 Speakers 渲染端点（被控端），或在观看端落真实播放设备；虚拟麦克风是远端应用录音的独立来源。概览 L69 记录运行时日志线索：`webrtc_core_audio_capture_thread`、`audio_capture_start requested target/track=`、`[Nevaudio/Conn][Policy] transition=disabled->enabled`、断线自动 `restore_mic`（属运行时观测，不在本轮三个静态样本内）。
- **机制推断**：`mic+spk` 模式与四组 `App fmt / Driver fmt` 标签表明用户态层在"应用期望格式 ↔ 驱动格式"之间做协商，并可能包含扬声器→麦克风的软件回环/旁路；但回环究竟发生在 `Nevaudiosdk.dll`、`streamer.dll` 还是策略层，本轮静态样本无法定位。
- **未确认**：是否存在"扬声器输出混音回灌到麦克风"（立体声混音式 loopback）；回环采样率/缓冲/延迟；远端音频流由哪个线程/模块写入端点；`mic+spk` 的确切语义。

### Q3. 独立麦克风策略

**结论：确证存在独立虚拟捕获端点（麦克风阵列前置），与渲染端点分离注册；策略面在用户态 DLL；静音/独占/增益/通道选择等具体策略未确认。**

- **确证**：`NeWaveMicArray1` 单独挂 `KSCATEGORY_CAPTURE`（INF L102），配独立拓扑 `NeTopologyMicArray1`；与扬声器 wave/topology 是两套子设备，命名、类别、端点属性全部分离。
- **确证**：端点枚举/状态面在 DLL：`EndpointsActive`/`EndpointDisabled`/`EndpointNotPresent`、`capture`/`render`/`microphone`；相邻串 `paused`、`pause_pending`（DLL `0x162860` 区段）；端点属性键 `PKEY_Device_FriendlyName`/`MatchingDeviceId`/`DriverInfPath`/`Service`/`Parent_InstanceId`/`DeviceInterface`（ASCII `0x160950`–`0x1609e8`）。
- **机制推断**：采集 pin 与渲染 pin 物理上经 topology 连通（`PcRegisterPhysicalConnection`），但两条流相互独立；麦克风内容来源由用户态策略层决定（喂远端音频、喂本机麦克风、静音/断路均可）。
- **未确认**：采集端点是否支持/强制静音、独占模式（exclusive）、音量/增益、通道选择；端点 enable/disable 的触发命令与权限；断线 `restore_mic` 的恢复条件（概览 L69 提及，本轮样本内未见实现）；麦克风阵列是否为多通道（阵列波束参数）。

### Q4. 签名校验

**结论：确证两套独立机制——(A) 驱动包 WHQL 目录签名 + INF DRM 签名等级；(B) 驱动内 ECDSA-P521/SHA-512 调用者验签（与输入驱动同构）。公钥 blob 与 .sig 配套文件未提取比对。**

#### 4.1 驱动包签名（确证）

- INF `[SignatureAttributes]`：`nevaudio.sys=SignatureAttributes.DRM`（L17）；`[SignatureAttributes.DRM] DRMLevel=1300`（L19-20）；`[SignatureAttributes.PETrust] PETrust=true`（L22-23）。
- CAT 成员（CAT 内明文文件名）：`nevaudio.inf`（off `0x1d4` 区段）、`nevaudio.sys`（off `0x2ea` 区段）；摘要级别串 `1.3.0.0`。
- 签名者：`Microsoft Windows Hardware Compatibility Publisher`（CAT off `0xfb9`，WHQL 签发）；证书链：`Microsoft Windows Third Party Component CA 2014` → `Microsoft Root Certificate Authority 2010`；时间戳：`Microsoft Time-Stamp Service` / `nShield TSS ESN:521A-05E0-D9471`（CAT off `0x2075`/`0x221e`/`0x3005`）；CAT 生成时间 2026-09-02/03（off `0x1fc5`、`0x310f`）。
- **机制推断**：`DRMLevel=1300` 对应 Windows 11 24H2+ 驱动签名等级口径（概览 §4 L89 记录）；本轮未单独解析 CAT 内签名版本字段，级别数值语义以微软官方文档为准。

#### 4.2 调用者验签（确证线索，细节未确认）

- `ksecdd.sys` 导入 10 条：`BCryptOpenAlgorithmProvider`、`BCryptHashData`、`BCryptFinishHash`、`BCryptCreateHash`、`BCryptDestroyHash`、`BCryptGetProperty`、`BCryptImportKeyPair`、`BCryptVerifySignature`、`BCryptDestroyKey`、`BCryptCloseAlgorithmProvider`。
- sys ASCII 日志串：`NeSigVerify: BCryptOpenAlgorithmProvider(ECDSA P521) 0x%08X`（off `0x21700`）、`NeSigVerify: BCryptOpenAlgorithmProvider(SHA512)`（off `0x21750`）。
- 配套进程/注册表/文件导入：`PsGetCurrentProcessId`、`PsGetProcessImageFileName`、`SeLocateProcessImageName`、`ZwOpenKey`/`ZwQueryValueKey`/`ZwEnumerateValueKey`、`ZwCreateFile`/`ZwReadFile`/`ZwClose`。
- **机制推断**：与概览 §4 L87 记录的 `uuycinput.sys NeAuthProcess` 同构——`IRP_MJ_CREATE` 时取调用进程映像名 → 读同名 `.sig` → 映像 SHA-512 分块哈希 → 硬编码公钥 `BCryptImportKeyPair` → `BCryptVerifySignature`，未通过即拒绝打开。注意：这是**调用者白名单验签**，与 §4.1 的驱动包签名是两套独立闸门。
- **未确认**：硬编码公钥 blob 是否在 sys 内及其长度/曲线参数；配套 `.sig` 文件清单；验签失败返回码与日志分支；被允许的调用进程名单。

### Q5. 用户态封装接口（`Nevaudiosdk.dll`）

**结论：确证为仅序号导出的 C++ 包装 DLL；职责覆盖驱动安装编排、服务/注册表管理、设备接口枚举匹配、设备通信（DeviceIoControl）与加密保护；导出函数语义与 IOCTL 码表未确认。**

#### 5.1 导出面（确证）

- 导出目录名 `Nevaudiosdk.dll`；**5 个序号导出，无符号名**：

| 序号 | RVA | 文件偏移 |
|---|---|---|
| ord 1 | `0x2420` | `0x1820` |
| ord 2 | `0x2b70` | `0x1f70` |
| ord 3 | `0x5100` | `0x4500` |
| ord 4 | `0x104e50` | `0x104250` |
| ord 5 | `0x5130` | `0x4530` |

- ord3/ord5 相邻（`0x5100`/`0x5130`）；4 号函数位于 `.text` 后段（`0x104e50`），体量与其余四个不同。**未确认**：各函数语义（初始化 / 驱动安装 / 端点启用 / 状态查询 / 卸载？）；是否存在延迟加载或运行时 `GetProcAddress` 二次解析（KERNEL32 已导入 `GetProcAddress`/`LoadLibraryW`/`LoadLibraryExW`）。

#### 5.2 导入面与职责分组（确证）

| 导入 DLL | 条数 | 关键条目 | 推断职责 |
|---|---|---|---|
| `KERNEL32.dll` | 128 | `CreateFileW`、`DeviceIoControl`、`ReadFile`/`WriteFile`、`CreateEventW`、`CreateThread`、`RegisterWaitForSingleObject`、`WaitForMultipleObjects`、`GetModuleHandleW`/`GetProcAddress` | 设备句柄通信、线程/事件等待、动态解析 |
| `ADVAPI32.dll` | 14 | `OpenSCManagerW`、`OpenServiceW`、`ControlService`、`QueryServiceConfigW`、`QueryServiceConfig2W`、`QueryServiceStatusEx`、`RegOpenKeyExW`/`RegQueryValueExW`/`RegCloseKey`、`CheckTokenMembership` | 服务启停/状态查询、注册表读取、令牌判断 |
| `SETUPAPI.dll` | 28 | `SetupDiGetClassDevsW`、`SetupDiEnumDeviceInfo`、`SetupDiGetDeviceRegistryPropertyW`、`SetupDiSetDeviceRegistryPropertyW`、`SetupDiOpenDevRegKey`、`CM_Reenumerate_DevNode`、`SetupDiCallClassInstaller`、`SetupDiBuildDriverInfoList`/`SetSelectedDriver`、`SetupUninstallOEMInfW`；ASCII 串 `UpdateDriverForPlugAndPlayDevicesW`（off `0x162a50`） | 驱动安装/设备枚举/端点属性改写/设备重枚举/卸载 |
| `OLE32.dll` | 5 | `CoInitializeEx`、`CoCreateInstance`、`CoTaskMemFree`、`PropVariantClear` | COM 激活（CoreAudio MMDevice 通道可能走此路） |
| `BCRYPT.dll` | 13 | `BCryptGenerateSymmetricKey`、`BCryptEncrypt`、`BCryptHash`、`BCryptGenRandom`、`BCryptOpenAlgorithmProvider`/`HashData`/`FinishHash` 等 | 对称加密/哈希/随机数，保护设备通信或配置 |
| `CRYPT32.dll` | 3 | `CryptDecodeObjectEx`、`CryptStringToBinaryA`、`CryptImportPublicKeyInfoEx2` | 公钥导入/编码对象解析 |
| `PROPSYS.dll` | 1 | `PropVariantToString` | 设备属性 PROPVARIANT 转字符串 |

#### 5.3 设备标识与通信线索（确证 / 机制推断）

- UTF-16 标识串：`nevaudio`（`0x1608e0`）、`nevaudio.sys`（`0x1608f8`）、`NEVirtualDevice\nevaudio`（`0x160918`）；注册表前缀 `SYSTEM\CurrentControlSet\Services\`（`0x161ee0`）；相对路径 `drivers\nevaudio\nevaudio.inf`（`0x161f80`）、`drivers\nevaudio\nevaudio.sys`（`0x161fc0`）；实例名前缀 `Nevaudiosdk_`（`0x162e58`）；日志路径 `..\log\server\log`（`0x15d438`）。
- 附带引用另一总线驱动：`negamebus.inf`、`NEVirtualDevice\negamebus`、`negamebus.sys`（DLL `0x162860` 区段）——`negamebus` 不在本轮样本内，与 nevaudio 的父子设备关系**未确认**。
- 设备匹配键：`matching_device_id`（UTF-16 `0x161268`）；`open`、`open_interface`（ASCII `0x161450`/`0x162020`）；路径前缀仅见通用 `\\?\`（UTF-16 `0x162380`）与 `\??\`（`0x161e90`），**未见固定 `\Device\…` / `\DosDevices\…` 符号链接名**。
- **机制推断**：通信链路为 SetupDi 枚举设备接口 → 按 MatchingDeviceId/ FriendlyName 匹配 → `CreateFileW` 打开接口句柄 → `DeviceIoControl` 下发命令；未走固定符号链接名。
- **未确认**：IOCTL 功能码（设备类型/功能码/访问方式）、输入输出结构体布局、句柄生命周期与并发模型；DLL 被哪个宿主进程加载、导入口令由谁编排（`GameViewerServer.exe`/`streamer.dll` 按禁令不反汇编，列入待验）。

---

## 3. 对照自研卡点（`AudioControl.cs`）

自研现状（已通读 `src\LanRemote.Agent\SystemTools\AudioControl.cs`，168 行）：

- 仅封装 CoreAudio `IMMDeviceEnumerator` → `GetDefaultAudioEndpoint(eRender, eMultimedia)` → `IAudioEndpointVolume`；对外暴露 `SetMute(bool, out detail)` 与 `TryGetMute(out bool)`。
- 接口声明含主音量/通道音量 scalar，但**当前无任何调用**；`eCapture` 分支未使用；无设备枚举、无格式协商、无驱动安装、无内核通信。

| # | 能力点 | GameViewer（nevaudio 包） | LanRemote 自研现状 | 差距判定 | 参考点 |
|---|---|---|---|---|---|
| 1 | **虚拟音频设备** | portcls 虚拟声卡：1 渲染端点 + 1 采集端点，PnP 真实枚举为 MEDIA 类设备（§2.1-2.2） | 无虚拟设备；只操作系统默认播放端点的静音 | **缺失** | MSVAD dual-stream 布局：render wave + capture wave + 各配 topology；INF 含 wave/midi/mixer 子类与 wdmaud 关联过滤 |
| 2 | **端点枚举与定位** | 按 `MatchingDeviceId`/`FriendlyName`/`DriverInfPath`/`Service` 枚举匹配；识别 Active/Disabled/NotPresent 状态（§5.2-5.3） | `GetDefaultAudioEndpoint` 取默认 render 端点，无枚举、无状态识别 | **缺失** | SetupDi/MMDevice 枚举全量端点并按设备 ID 定位；端点状态三态探针 |
| 3 | **采集（麦克风）通道** | 独立 `NeWaveMicArray1` 捕获端点，事件驱动模式（§2.2/Q3） | `EDataFlow.eCapture` 已枚举但未实现；无虚拟麦克风 | **缺失** | 独立 capture wave 子设备 + topology；端点属性 Association/EventDriven |
| 4 | **驱动安装/卸载编排** | DLL 集成 `UpdateDriverForPlugAndPlayDevicesW`、SetupDi 安装/重枚举/卸载、服务启停、注册表读取（§5.2） | 无 setupapi 路径；无服务管理代码 | **缺失** | wrapper 分层：安装编排 → 设备匹配 → 端点策略 → 通信 |
| 5 | **格式协商** | Speaker/Microphone 各一对 `App fmt`/`Driver fmt` 标签（§2.2） | 无格式枚举/协商；未读端点 PCM 格式 | **缺失** | 应用格式与驱动格式对齐探针（参考 VHF 报告的"布局自检"思路） |
| 6 | **内核通信通道** | 设备接口句柄 + `DeviceIoControl`；BCrypt 对称加密/哈希保护（§5.2-5.3） | 无内核音频设备、无 IOCTL 通道 | **缺失** | 接口句柄打开方式、命令面设计（待验后再定） |
| 7 | **签名/验签闸门** | 包级 WHQL + `DRMLevel=1300`/`PETrust=true`；调用者级 ECDSA-P521/SHA-512 验签（§4） | 未涉及音频驱动签名；自研 VHF 侧测试签名卡点已记录（概览/VHF 报告 §0） | **缺失（产品化前规划项）** | 发布路径二选一：WHQL 目录签名，或测试签名+`testsigning`（Secure Boot 约束）；调用者验签可后置 |
| 8 | **回环策略** | `mic+spk` 模式、端点 enable/disable/挂起、断线 `restore_mic` 线索（§2.3/Q3） | 无回环概念；静音开关不区分会话/端点 | **缺失** | 先定产品取向：仅"远端声音落本机"还是要"扬声器回灌麦克风"，再决定驱动内混音还是用户态回环 |

> 口径提醒：自研当前处于"只有系统默认端点静音"阶段；虚拟声卡属新能力位，与 VHF 驱动同属"代码/签名未真机加载"风险类别，任何端点枚举/回环结论在真机闭环前不得表述为已可用。

## 4. 静态待验清单（需真机配对会话 / 调试器 / 目标样本）

1. **设备树与端点实测**：配对会话后用 `IMMDeviceEnumerator` 枚举 eRender/eCapture，核对 FriendlyName、端点状态、事件驱动属性；确认 `nevaudio` 服务加载状态与 PnP 节点（HW ID `NEVirtualDevice\nevaudio`）。
2. **KS pin 与格式描述符**：解析 sys 内 KS 过滤器/pin/`KSFORMAT` 表——pin 数量/方向/类别、采样率、位深、声道、采样类型、是否事件驱动；对照 DLL 四组 `App fmt / Driver fmt` 标签。
3. **回环数据流**：定位渲染端点 PCM 的写入方线程（WebRTC 解码 / streamer / wrapper）；确认是否存在 spk→mic 混音回灌；测回环缓冲、延迟、采样率；核实 `mic+spk` 模式语义。
4. **麦克风策略**：采集端点静音/独占/增益/通道选择实现；enable/disable/paused 命令入口；断线 `restore_mic` 触发条件与恢复动作；麦克风阵列通道数/波束参数。
5. **DLL 接口面**：调试器attach 宿主进程，解析 5 个序号导出的入参/返回值与调用顺序；提取 IOCTL 功能码表与结构体；确认是否动态解析其他 DLL 接口。
6. **验签细节**：提取 sys 内 ECDSA-P521 公钥 blob；定位配套 `.sig` 文件与允许进程名单；跟踪验签失败分支返回码；在本机 Windows 版本下核实 `DRMLevel=1300`/`PETrust` 的实际加载行为与 Secure Boot 兼容性。
7. **negamebus 关系**：补齐 `negamebus.inf/.sys` 样本，确认其是否为 nevaudio（及其他 NEVirtualDevice 设备）的父总线。
8. **大文件（按禁令不反汇编，仅列待验）**：`streamer.dll`(20MB)、`nemu-api.dll`(10.5MB)、`remote-nemu-api.dll`(4.9MB)、`GameViewerServer.exe`(34MB) 中与音频相关的线程创建、端点写入、策略下发、wrapper 加载与命令编排，留待具备真机会话与调试条件后再分析。

## 5. 附录：证据索引

| 证据 | 位置 | 等级 |
|---|---|---|
| MEDIA 类 / ClassGUID / HW ID / DriverVer / PnpLockDown | nevaudio.inf L3-8, L29 | 确证 |
| KS 子类 wave,midi,mixer；AssociatedFilters | nevaudio.inf L38, L46 | 确证 |
| 4 组 AddInterface（render/topology/capture） | nevaudio.inf L93-104 | 确证 |
| 端点 Association=KSNODETYPE_ANY、EventDriven=1 | nevaudio.inf L67-68, L84-85 | 确证 |
| 服务类型/启动类型/二进制路径 | nevaudio.inf L107-114 | 确证 |
| 设备 ACL（含 WD/RC 访问）、DeviceType 0x1D | nevaudio.inf L120-121 | 确证 |
| DRMLevel=1300、PETrust=true | nevaudio.inf L17-23 | 确证 |
| KmdfLibraryVersion 1.15 | nevaudio.inf L123-126 | 确证 |
| portcls.sys 9 条导入 | nevaudio.sys 导入表 | 确证 |
| WDFLDR.SYS 5 条、ksecdd.sys 10 条、ntoskrnl 53 条、HAL 1 条、WppRecorder 4 条 | nevaudio.sys 导入表 | 确证 |
| 4 个子设备名 UTF-16 | sys off `0xe510/0xe538/0xe558/0xe580` | 确证 |
| KSCATEGORY_AUDIO / 麦克风阵列 GUID 二进制 | sys off `0xe260` / `0xe240` | 确证 |
| `NeSigVerify` ECDSA P521 / SHA512 日志串 | sys off `0x21700` / `0x21750` | 确证 |
| PDB 路径 `NE.VirtualAudioCard` | sys `0x10798`；dll `0x1732e8` | 确证 |
| 私有 GUID + `SAMPLE_IDENTIFIER` 标签 | sys off `0x22662` | 确证（用途未确认） |
| 版本资源字符串 | sys/dll `.rsrc` VS_VERSION_INFO | 确证 |
| 5 个仅序号导出 RVA/偏移 | Nevaudiosdk.dll 导出表 | 确证 |
| 导入分组（KERNEL32/ADVAPI32/SETUPAPI/OLE32/BCRYPT/CRYPT32/PROPSYS） | dll 导入表 | 确证 |
| 设备/服务/注册表/路径字符串 | dll off `0x1608e0`–`0x162e58`、`0x15d438` | 确证 |
| 端点状态/角色/格式标签 | dll off `0x161c60`–`0x162080` | 确证 |
| CAT 成员 `nevaudio.inf`/`nevaudio.sys`、WHQL 签名者、证书链、时间戳 | nevaudio.cat off `0x1d4`/`0x2ea`/`0xfb9`/`0x2075` 等 | 确证 |
| WebRTC 音频线程、Policy transition、restore_mic 运行时线索 | 概览 L69（运行时日志，非本轮样本） | 机制推断（转引既有观测） |
| MSVAD dual-stream 布局归属 | 由 INF 结构 + portcls 导入集合推断 | 机制推断 |
| 回环发生层、IOCTL 码表、导出函数语义、公钥/.sig 清单 | 未反汇编 / 未真机 | 未确认 |
