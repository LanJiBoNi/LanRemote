# P1-B · 虚拟手柄总线（R6）对标报告：GameViewer ViGEmBus + `XInput9_1_0.dll`

> 任务：对 GameViewer 样本做**只读静态分析**，产出虚拟手柄总线对标材料，回答四问：① 虚拟手柄类型；② 会话创建与状态帧提交路径；③ `raw_control` 互斥路由；④ XInput 转发面。
> 样本根（只读）：`D:\ProgramFiles\GameViewer\bin\`。大二进制（`streamer.dll` 20 MB、`nemu-api.dll` 10.5 MB、`remote-nemu-api.dll` 4.9 MB、`GameViewerServer.exe` 34 MB）本轮**未反汇编**，其手柄相关线索只引用既有报告或静态字符串，列入静态待验清单。
> 自研侧只读对照：`src/LanRemote.Agent/Input/GamepadInjector.cs`、`src/LanRemote.Client/Input/GamepadPoller.cs`、`src/LanRemote.Shared/Features.cs`。
> 日期：2026-12-12。分析工具：`D:\ProgramFiles\miniconda3\python.exe` + pefile 2024.8.26 + capstone 5.0.7。

## 0. 证据等级口径（与 P1-A 一致）

- **确证**：PE 头 / 导入表 / 导出表 / INF / 版本资源 / 字符串可直接引用，附文件偏移或 VA。
- **机制推断**：由实现结构、公开 ViGEm 架构常识或旧报告字符串推断，未在真机/调试器中验证。
- **未确认**：缺样本、未加载验证或本轮按规则未展开。

> 口径提醒：本报告对总线内部 IOCTL 报文布局的描述，凡未在样本里逐字段还原的，一律标**机制推断**或**未确认**，不得当成已闭环事实。

---

## 1. 样本清单与静态指纹

| 文件 | 大小 | SHA256（前 16 字节） | 角色 | 证据等级 |
|---|---|---|---|---|
| `drivers\ViGEmBus\ViGEmBus.sys` | 249,400 B | `B6D6FA5CA8334368F…158B0A11C` | KMDF 虚拟手柄总线驱动（Nefarius ViGEmBus 1.21.442.0） | 确证 |
| `drivers\ViGEmBus\ViGEmBus.inf` | 3,768 B | `6E92EDC8548AFCC2…48A964` | 总线安装信息（硬件 ID / 服务 / KMDF 版本） | 确证 |
| `drivers\ViGEmBus\ViGEmBus.cat` | 11,882 B | `44F7EACB1FC7F612…D7158FF6` | WHQL 签名目录 | 确证 |
| `XInput9_1_0.dll`（`bin\` 根） | 22,008 B | `DC5F8C5CC5A8E292…CE58578` | XInput 门面垫片（转发系统 XInput1_4） | 确证 |

### 1.1 `ViGEmBus.sys` PE 摘要（确证）

- 机器类型 `0x8664`（AMD64），9 个节，子系统 `1`（原生驱动），ImageBase `0x140000000`，SizeOfImage `0x40000`。
- **无导出表**（内核驱动，入口为 KMDF `DriverEntry`，不向用户态导出函数）。
- 导入表：
  - `ntoskrnl.exe`：`IoGetDeviceInterfaces`、`ZwOpenKey`/`ZwQueryValueKey`/`ZwWriteFile`、`SeTokenIsAdmin`、`PsCreateSystemThread`/`PsTerminateSystemThread`、`ExAllocatePoolWithTag`/`ExFreePoolWithTag`、`KeInitializeEvent`/`KeWaitForSingleObject`、`RtlInitUnicodeString`、`MmGetSystemRoutineAddress` 等；
  - `WDFLDR.SYS`：`WdfVersionBind`/`WdfVersionUnbind`/`WdfVersionBindClass`/`WdfVersionUnbindClass`（KMDF 类绑定）；
  - `WppRecorder.sys`（WPP 跟踪）、`HAL.dll`（`KeQueryPerformanceCounter`）、`ext-ms-win-ntos-werkernel-l1-1-1.dll`（WerLiveKernel* 实时转储）。
- 版本资源（`.rsrc`）：FileDescription `Virtual Gamepad Emulation Framework Bus Driver`；FileVersion / ProductVersion `1.21.442.0`；OriginalFilename `ViGEmBus.sys`；LegalCopyright `(C) 2016-2022 Nefarius Software Solutions e.U.`。
- PDB 路径（ASCII，文件偏移 `0x1D510` / VA `0x14001EB10`）：`C:\projects\vigembus\bin\x64\ViGEmBus.pdb`。

### 1.2 INF 关键行（确证）

| 行号 | 内容 | 含义 |
|---|---|---|
| 35–37 | `Signature="$WINDOWS NT$"`；`Class=System`；`ClassGuid={4D36E97D-E325-11CE-BFC1-08002BE10318}` | 系统设备类（总线本身，不是 HID 类） |
| 39 | `CatalogFile=ViGEmBus.cat` | 签名目录关联 |
| 40 | `DriverVer = 08/30/2022,1.21.442.0` | 驱动版本与 .cat 时间戳一致 |
| 63 / 66 / 69 | `%ViGEmBus.DeviceDesc%=ViGEmBus_Device, Nefarius\ViGEmBus\Gen1`（NTamd64 / NTx86 / NTARM64） | 总线硬件 ID：`Nefarius\ViGEmBus\Gen1` |
| 84–87 | `ServiceType = 1`（`SERVICE_KERNEL_DRIVER`）；`StartType = 1`（`SERVICE_SYSTEM_START`）；`ServiceBinary = %12%\ViGEmBus.sys` | 内核驱动，系统启动 |
| 106–108 | `KmdfService = ViGEmBus, ViGEmBus_wdfsect`；`KmdfLibraryVersion = 1.15` | 基于 KMDF 1.15 |
| 114–115 | 设备描述 `Nefarius Virtual Gamepad Emulation Bus`；服务描述 `Nefarius Virtual Gamepad Emulation Service` | 设备/服务名 |

### 1.3 `.cat` 签名链（确证，静态读取）

- 发布者：`Microsoft Windows Hardware Compatibility Publisher`（WHQL  attestation 目录签名）；
- 证书链：`Microsoft Root Certificate Authority 2010` → `Microsoft Windows Third Party Component CA 2014`；时间戳服务 `Microsoft Time-Stamp PCA 2010` / Thales TSS ESN `12BC-E3AE-74EB1`；签名时间 `2022-08-30 10:23:09`，与 INF `DriverVer` 同日。
- 结论：总线驱动走微软 WHQL 签名，非测试签名；在 HVCI / Secure Boot 环境下可加载（公开资料对照，样本内未做加载验证——**未确认**本机加载状态）。

---

## 2. 问题一：总线暴露的是哪种虚拟手柄？

### 2.1 结论

**总线同时支持两类子设备：Microsoft Xbox 360 兼容手柄（XUSB）与 Sony DualShock 4（DS4）；GameViewer 业务侧实际走哪一类，本轮样本未在用户态二进制中确认。** 既有报告按"虚拟 Xbox 360 手柄"定性（见 §5 引用），总线字符串证据与该定性一致，但 DS4 分支在驱动内完整存在。

### 2.2 证据：驱动内设备枚举字符串（确证，UTF-16，文件偏移 / VA）

| 文件偏移 | VA | 字符串 | 归属 |
|---|---|---|---|
| `0x1B4F0` | `0x14001C0F0` | `USB\MS_COMP_XUSB10` | Xbox 360（XUSB）兼容 ID：微软 XUSB1.0 兼容描述符 |
| `0x1B380` | `0x14001BF80` | `USB\Class_03&SubClass_00&Prot_00` | XUSB HID 类接口 ID（class 03 = HID） |
| `0x1B3D0` | `0x14001BFD0` | `USB\Class_03&SubClass_00` | 同上（短格式） |
| `0x1B410` | `0x14001C010` | `USB\Class_03` | 同上（短格式） |
| `0x1CF78` | `0x14001E578` | `Virtual Xbox 360 Controller` | XUSB 子设备 FriendlyName |
| `0x1B520` | `0x14001C120` | `USB\Class_FF&SubClass_5D&Prot_01` | DS4 接口 ID：厂商类 `0xFF` / 子类 `0x5D` / 协议 `0x01` |
| `0x1B570` | `0x14001C170` | `USB\Class_FF&SubClass_5D` | DS4（短格式） |
| `0x1B5B0` | `0x14001C1B0` | `USB\Class_FF` | DS4（短格式） |
| `0x1B440` | `0x14001C040` | `DualShock` | DS4 分支标识 |
| `0x1CBA8` | `0x14001E1A8` | `Virtual DualShock 4 Controller` | DS4 子设备 FriendlyName |
| `0x1B310` | `0x14001BF10` | `USB\VID_%04X&PID_%04X&REV_0100` | 运行时拼装 VID/PID/版本号 |
| `0x1B350` | `0x14001BF50` | `USB\VID_%04X&PID_%04X` | 运行时拼装 VID/PID |
| `0x1B430` | `0x14001C030` | `Targets` | 子设备集合节点 |
| `0x1B470` | `0x14001C070` | `TargetMacAddress` | DS4 配对 MAC 地址字段 |
| `0x1B460` / `0x1B4E0` | `0x14001C060` / `0x14001C0E0` | `%04d` / `%02d` | 编号 / MAC 段格式化 |

### 2.3 证据：DS4 路径内的 4CC 立即数（确证为代码常量；语义为机制推断）

- 文件偏移 `0x2F45` / VA `0x140003B45`：`mov eax, 0x55345344`（ASCII `"DS4U"`）；
- 文件偏移 `0x2F76` / VA `0x140003B76`：`mov edx, 0x41553453`（ASCII `"DS4UA"`）。

两者出现在 DS4 报文处理代码段（紧邻 `ff 15` 间接调用）。**语义未确认**：对照公开 ViGEmBus 结构定义前，只能记为 DS4 路径的报文/目标类型魔数；不排除是报告头或用户标识字段。

### 2.4 旁证与判定

- INF 硬件 ID 只描述总线本身 `Nefarius\ViGEmBus\Gen1`；子设备 VID/PID 由驱动运行时按目标类型拼装（`USB\VID_%04X…` 格式串）。公开 ViGEmBus 资料对照：XUSB 目标常用 VID `0x045E`（Microsoft）/ PID `0x028E`，DS4 目标常用 VID `0x054C`（Sony）/ PID `0x05C4`——**样本内未检出写死的 VID/PID 立即数，上述取值为机制推断，未确认**。
- 驱动导入表无 `WdfUsbTargetDevice*` 系列函数：它不是真实 USB 总线，而是 KMDF 根总线枚举虚拟 PDO（机制推断，与公开 ViGEmBus 架构一致）。
- **判定**：
  - "总线能长出 XUSB360 与 DS4 两类虚拟手柄"：**确证**（设备 ID 格式串 + 两组 FriendlyName 并存）。
  - "GameViewer 本次会话实际创建的是哪一类"：**未确认**（决定方在 `GameViewerServer.exe` / `vi_g_em_sdk.cpp`，大二进制未展开）。
  - 旧报告口径"虚拟 Xbox 360 手柄"：**机制推断偏向 XUSB**（XInput 门面 + 旧报告定性），与 DS4 分支并存不矛盾。

---

## 3. 问题二：会话创建与状态帧提交路径

### 3.1 结论分层

| 层 | 结论 | 等级 |
|---|---|---|
| 总线安装 | INF/服务随被控端部署；内核驱动 SYSTEM_START，KMDF 1.15，WHQL 签名 | 确证 |
| 用户态 → 总线通道 | 用户态经设备接口符号链接 `CreateFile` 打开总线句柄，再以 `DeviceIoControl`(IOCTL) 完成"挂载目标 → 提交状态帧 → 拔目标" | 机制推断（总线 DMF IoctlHandler 结构确证；具体链接名/IOCTL 码未静态还原） |
| 状态帧提交 | 每帧把手柄报文经 IOCTL 写入总线，总线在虚拟 PDO 上更新状态，XInput/DirectInput 栈照常读取 | 机制推断 |
| 反向通道（震动） | 游戏 `XInputSetState` 的震动包经系统栈下行到总线，总线以异步通知回传给用户态 | 机制推断（公开架构对照；样本内未定位通知 IOCTL） |

### 3.2 总线侧结构证据（确证）

- **DMF IoctlHandler 模块**（Device Module Framework，封装 IOCTL 分发表）：
  - ASCII `0x1B680` / VA `0x14001C280`：`C:\projects\DMF\Dmf\Modules.Library\Dmf_IoctlHandler.c`；
  - ASCII `0x1C8C8` / VA `0x14001DEC8`：`WdfCustomType_DMF_IoctlHandler`；
  - ASCII `0x1D098` / VA `0x14001E698`：`DMF_CONTEXT_IoctlHandler`；
  - ASCII `0x38D40` / VA `0x14003B940`：`IoctlHandler`。
  - 旁证：同串簇列出 DMF 模块 `BufferPool`、`HashTable`、`RingBuffer`、`BufferQueue`、`Bridge`、`Doorbell`、`NotifyUserWithRequest`、`NotifyUserWithRequestMultiple`、`LiveKernelDump`、`CrashDump`、`BufferQueue` 等（`.rdata` 自定义类型表）——`RingBuffer`/`BufferQueue` 与帧队列吻合（机制推断）。
- `.rdata` 内检出 4 个疑似 CTL_CODE 表项（解码：DeviceType `0x22` = `FILE_DEVICE_UNKNOWN`）：

  | VA | 原始值 | 解码（func / method / access） |
  |---|---|---|
  | `0x14001F424` | `0x226408` | func `0x1902`，METHOD_BUFFERED，FILE_ANY_ACCESS |
  | `0x14001F5C0` | `0x22011A` | func `0x46`，METHOD_OUT_DIRECT，FILE_ANY_ACCESS |
  | `0x14001FCC0` | `0x22E408` | func `0x3902`，METHOD_BUFFERED，FILE_ANY_ACCESS |
  | `0x14001FE30` | `0x22011C` | func `0x47`，METHOD_BUFFERED，FILE_ANY_ACCESS |

  **未确认**：这些 dword 是否全部为 IOCTL 码、各自对应"挂载/提交/通知/拔出"中的哪一个，需对照 DMF IoctlHandler 表结构或公开 ViGEmBus 头文件逐位核对；本轮未逐反汇编该表。
- 导入 `IoGetDeviceInterfaces`：总线按设备接口类枚举/暴露用户态可打开的接口；`SeTokenIsAdmin` 出现在导入表，提示打开或安装路径上有管理员身份判定（机制推断，调用点未定位）。
- 注册表参数：UTF-16 `0x1C2A0` / VA `0x14001D8A0` `MaxReportSizeInMB`；`0x1C2D0` / VA `0x14001D8D0` `\Registry\Machine\SYSTEM\CurrentControlSet\Control\LKMDTel`。**未确认**：`LKMDTel` 键名非公开 ViGEmBus 标准路径命名，用途（报文大小上限？遥测？）需真机注册表对照。

### 3.3 用户态编排线索（仅旧报告静态引用，本轮未反汇编大文件）

- 既有报告（《键鼠注入逆向报告》:60）记录的 PDB/源码路径串：`src/server_core/business/input/vi_g_em_sdk.cpp`、`support/driver/vi_g_em_helper.cpp`——即用户态"手柄 SDK 封装 + 驱动助手"两层。
- 本轮对 `drivers\DriverHelper.exe`（554,488 B）做静态串扫描：**未检出** `ViGEm`/`vigem`/`XInput`/`xinput`/`DS4`/`Xbox`/`Gamepad` 任何串。结合旧报告其产品枚举为 `uuycinput|gvinput|nevaudio`，可判定：**总线的安装/挂载/帧提交不走 DriverHelper 命令行协议，而由 `GameViewerServer.exe` 内的 `vi_g_em_sdk`/`vi_g_em_helper` 直接完成**（确证：扫描阴性；机制推断：归属进程）。
- 公开 ViGEmBus 客户端惯例对照（机制推断，非样本直接证据）：`CreateFileW(L"\\\\.\\Nefarius\\ViGEmBus", …)` 打开总线 → 创建目标句柄（XUSB360 / DS4）→ 循环 `IOCTL_*_SUBMIT_REPORT` 提交报文 → 会话结束拔出目标并关闭句柄。样本内**未检出** `\\.\` 形式的符号链接字面量，链接名由设备接口 GUID 在运行时生成，具体名称与接口 GUID 角色**未确认**。

### 3.4 待还原的报文面（未确认）

- XUSB 报告帧字段布局（包头 / wButtons / 双扳机 / 四摇杆 int16 / 方向键等）；
- DS4 报告帧字段布局（含 `TargetMacAddress`、触摸板/陀螺仪字段是否启用）；
- 目标槽位分配、多目标并发上限；
- 震动输出通知的 IOCTL 与完成例程形态。

---

## 4. 问题三：`raw_control` 互斥路由（先手柄后键鼠）

### 4.1 本轮样本内的直接证据

**本轮四个小样本里没有 `raw_control`、`helper`、`vi_g_em_sdk` 串簇**：`ViGEmBus.sys` 是内核总线，不含控制报文路由逻辑；`XInput9_1_0.dll` 是 XInput 垫片，不含路由；`DriverHelper.exe` 扫描阴性（见 §3.3）。路由决策位于被控端编排进程（`GameViewerServer.exe`，34 MB，按规则本轮未反汇编）。

### 4.2 引用既有报告的静态字符串线索（确证：旧报告原文可查；证据等级沿用旧报告——字符串层，未逐指令反汇编）

- 《键鼠注入逆向报告》:403 —— 旁路对照表：

  > | 手柄 | ViGEm（虚拟 Xbox 360） | `vi_g_em_sdk.cpp` / `support/driver/vi_g_em_helper.cpp`、55 处 ViGEm 串、`drivers\ViGEmBus`、`stage=raw_control vigem_handled=1 keyboard_handled=0` |

- 《键鼠注入逆向报告》:407 —— 路由语义原文：

  > `raw_control` 这条日志说明：**同一帧控制报文会先给 ViGEm，再给键鼠，互斥处理**（`vigem_handled=1 keyboard_handled=0`），避免一个报文被两条路径重复消费。

- 《键鼠注入逆向报告》:60 —— 同目录模块串：`input_module.cpp`、`input_driver_runtime.cpp`、`keyboard_mouse_runner.cpp`、`vi_g_em_sdk.cpp`、`support/input/input_injector.cpp`、`support/driver/vi_g_em_helper.cpp` 等。
- 《全模块分析》:43 / :65 —— "Xbox 360 手柄模拟，配合 `XInput9_1_0.dll` 代理"，手柄通道判定**确证**（模块清单层）。

### 4.3 机制推断（由上述日志字段与输入模块结构推断，未动态验证）

1. **单帧互斥消费**：一帧远端控制报文进入 `input_module` 后，`raw_control` 阶段先尝试手柄通道（ViGEm 目标）；`vigem_handled=1` 时该帧不再下发键鼠（`keyboard_handled=0`），反之手柄未接管才落键鼠通道。
2. **优先级方向**：日志字段顺序 `vigem_handled` 在前、`keyboard_handled` 在后，旧报告表述为"先给 ViGEm，再给键鼠"；这与会话建立时是否优先创建虚拟手柄、手柄断开后是否回退键鼠映射，属于状态机细节，**未确认**。
3. **跨通道状态守恒**：手柄接管期间键鼠侧不应残留按键；通道切换前是否做 neutral 重放（对标键鼠侧 §4.4 的 `neutral_rebroadcast` 机制），**未确认**。

### 4.4 未确认项

- `raw_control` 完整字段集（除 `vigem_handled` / `keyboard_handled` 外是否有 `stage` 以外的裁决原因码）；
- 手柄通道不可用时的降级路径（回退键鼠映射 / 丢弃 / 排队）；
- 多观看者、本机回放与手柄通道并存时的合并/抬键语义（键鼠侧已有句柄 OR 合并证据，手柄侧未见对应材料）。

---

## 5. 问题四：`XInput9_1_0.dll` 转发面

### 5.1 结论

`XInput9_1_0.dll` 是一个**薄转发垫片（proxy shim）**：懒加载系统 `XInput1_4.dll`，按导出名取函数指针后尾调用转发；**自身不连 ViGEmBus、不生成手柄报文、不做 XInput 协议模拟**。版本资源伪装成微软 "XNA Common Controller" / 10.0.19041.1 旧版垫片外形。虚拟手柄能被 XInput 读到，靠的是总线长出的 XUSB 设备挂到系统 `xusb22.sys` 栈，而不是这个 DLL 钩出来的。

### 5.2 PE 摘要（确证）

- AMD64，Subsystem `2`（GUI），6 个节，ImageBase `0x180000000`，SizeOfImage `0x7000`。
- 导出表（`XINPUT9_1_0.dll`，无转发器标志，均为 .text 内桩函数）：

  | 序号 | 导出名 | RVA |
  |---|---|---|
  | 1 | `DllMain` | `0x1010` |
  | 2 | `XInputGetCapabilities` | `0x11E0` |
  | 3 | `XInputGetDSoundAudioDeviceGuids` | `0x1250` |
  | 4 | `XInputGetState` | `0x1160` |
  | 5 | `XInputSetState` | `0x11A0` |

  **未导出**：`XInputEnable`、`XInputGetBatteryInformation`、`XInputGetRawInputDeviceInfo`、`XInputGetKeystroke`（表内无这些条目）。
- 导入表：
  - `msvcrt.dll`：`malloc`/`free`/`_initterm`/`__C_specific_handler`/`_XcptFilter`/`_amsg_exit`；
  - `KERNEL32.dll`：`LoadLibraryExW`、`GetProcAddress`、`FreeLibrary`、`QueryPerformanceCounter`、`GetTickCount`、`GetSystemTimeAsFileTime`、`GetCurrentProcessId`/`GetCurrentThreadId`、`Sleep`、`GetCurrentProcess`、`SetUnhandledExceptionFilter`/`UnhandledExceptionFilter`/`RtlCaptureContext`/`RtlLookupFunctionEntry`/`RtlVirtualUnwind`/`TerminateProcess`。
  - **无任何 `ntoskrnl`/设备 IOCTL/ViGEm 相关导入**。

### 5.3 懒加载解析器（确证，反汇编桩函数）

解析器位于 VA `0x180001050`：

1. 缓存模块句柄槽非空则直接复用；为空则 `LoadLibraryExW`：
   - 模块名（UTF-16，VA `0x180002268` / 文件偏移 `0x1668`）：`XInput1_4.dll`；加载标志 `0x800`。
2. 依次 `GetProcAddress` 三个导出名（ASCII 名表）：

   | VA | 文件名偏移 | 解析到的符号 |
   |---|---|---|
   | `0x180002288` | `0x1688` | `XInputSetState` |
   | `0x180002298` | `0x1698` | `XInputGetState` |
   | `0x1800022A8` | `0x16A8` | `XInputGetCapabilities` |

3. 任一失败：`FreeLibrary` 释放模块，返回状态 `0x7F`（`ERROR_PROC_NOT_FOUND`）；三个槽位任一为空都走释放路径。
4. 各导出桩：先调解析器，成功则按原参数尾调用缓存的系统函数指针；失败则不转发。

### 5.4 各导出桩行为（确证 / 机制推断）

- `XInputGetState`（`0x1160`）：解析成功 → 转发 `(dwUser, pState)`；失败返回非零状态，不填状态。
- `XInputSetState`（`0x11A0`）：同上，转发震动/灯效输出包。
- `XInputGetCapabilities`（`0x11E0`）：转发 `(dwUser, dwFlags, pCaps)`；**失败兜底**：向输出结构写一份默认能力（VA `0x180002250` 处 16 字节 `01 01 04 00 FF F3 01 01 01 00 01 00 01 00 01 00` + `+0x10` 处 dword），避免调用方读到未初始化内存。
- `XInputGetDSoundAudioDeviceGuids`（`0x1250`）：
  - `pRenderGuid` / `pCaptureGuid` 任一为空 → 返回 `0xA0`（参数错误）；
  - 先把两个 16 字节 GUID 槽清零，再带栈缓冲转发缓存指针；
  - **未确认**：第四个缓存槽在解析器里未见对应第四个 `GetProcAddress` 名表项，其绑定对象（是否复用 `XInputGetCapabilities` 槽或独立符号）本轮未还原。

### 5.5 DSound 音频 GUID 接口用途（机制推断，XInput 公开语义）

`XInputGetDSoundAudioDeviceGuids` 返回手柄耳机的渲染/采集 DSound 设备 GUID（耳机音箱 + 麦克风）。虚拟手柄无真实音频设备，垫片在转发前先把两个 GUID 清零；总线侧是否为虚拟目标提供音频节点，样本内无证据（对照键鼠报告：音频走独立的 `nevaudio.sys` 虚拟声卡通道，与手柄 DSound GUID 不是同一条链路）。

### 5.6 版本资源与签名（确证静态内容；有效性未验证）

- 版本资源：CompanyName `Microsoft Corporation`；FileDescription `XNA Common Controller`；FileVersion / ProductVersion `10.0.19041.1 (WinBuild.160101.0800)`；InternalName `Xinput9_1_0`；OriginalFilename `Xinput9_1_0.dll`；PDB（ASCII `0x172C`）`XInput9_1_0.pdb`。
- 资源内嵌入 DigiCert 链串：`DigiCert Trusted G4 Code Signing RSA4096 SHA384 2021 CA`、`DigiCert, Inc.`、证书有效期 `2021-04-29` → `2036-04-28`。**未确认**：Authenticode 签名是否有效、链是否被系统信任，本轮未做签名校验（规则：不绕过验签，也不提取证书私钥）。
- **部署形态未确认**：该垫片是放在被控端目录供老游戏按目录加载（proxy-DLL 投放），还是由宿主进程显式 `LoadLibrary` 调用，需真机进程模块列表核对。

---

## 6. 对照自研卡点（自研手柄现状 → 上真 ViGEm 需补齐的面）

### 6.1 自研现状（确证，源码只读引用）

| 环节 | 现状 | 出处 |
|---|---|---|
| 采集（客户端） | 后台线程轮询**本地物理手柄**：`xinput1_4.dll` → 失败回退 `xinput9_1_0.dll`；`Sleep(8)` 约 120 Hz；包号/死区变化检测才上报；断线自动停发默认态 | `GamepadPoller.cs:31-35`（两个 P/Invoke）、`:63-103`（轮询/去抖）、`:104-143`（双通道回退） |
| 线上注入（被控端） | **无虚拟手柄**：`GamepadInjector` 把手柄状态映射成键盘扫描码 + 相对鼠标 + 扳机→鼠标左右键；左摇杆 WASD、右摇杆视角、肩键/ABXY/十字键映射固定表 | `GamepadInjector.cs:58-82`（映射编排）、`:101-157`（按键/摇杆/扳机落地） |
| 线路报文 | `GamepadState` 12 字节：wButtons（`GamepadButtons`，位布局对齐 XInput `wButtons`）+ 双扳机 byte + 四摇杆 int16；序列化 16 字节写槽 | `Features.cs:183-242` |
| 会话清理 | 断线/会话结束 `ReleaseAll()` 抬中性态（只覆盖已映射的键鼠键位） | `GamepadInjector.cs:85-99` |

**差距本质**：自研链路在被控端对游戏呈现的仍是**键鼠**；远端手柄只是"被翻译成键鼠的输入源"。游戏内按 XInput 设备枚举、手柄专属提示、手柄震动、DS4 特性均不可见。

### 6.2 上真 ViGEm 虚拟手柄需要补齐的面（按依赖顺序）

1. **总线获取与设备打开**
   - 部署/检测 ViGEmBus（INF+sys+cat 三件套，WHQL 签名）；运行时枚举设备接口、`CreateFile` 打开总线句柄；处理未安装/无权限/旧版本降级。
   - 对照 GV：总线由宿主进程内 SDK 直连，不经 DriverHelper CLI（§3.3）；自研可复用现有驱动安装助手形态，但产品枚举要新增 `vigem` 项。
2. **目标生命周期管理**
   - 会话开始：创建目标（先定 XUSB360 还是 DS4；建议首版 XUSB360，XInput 兼容性最广）；保存目标句柄；会话结束/断线拔出目标、释放总线句柄。
   - 槽位管理：多目标并发、目标断开回调、句柄归属校验（对标键鼠驱动的句柄上下文模式）。
3. **状态帧提交面**
   - 把现有 `GamepadState` 12 字段直接装入 XUSB 报告帧（wButtons / 扳机 / 四摇杆 int16 已对齐）；补齐包号（`dwPacketNumber` 递增）、Guide/系统键位、报告长度与校验；按帧 IOCTL 提交，失败计数/回滚。
   - 补齐轮询节奏与丢帧策略（现有客户端 8 ms 轮询可沿用；被控端提交频率、ring buffer 水位需真机定标）。
4. **反向通道（震动/灯效）**
   - 接收系统栈下行的震动包（`XInputSetState` → 总线通知），回传客户端；现有报文结构无震动字段，需在 `Shared` 增下行通道。
5. **`raw_control` 互斥裁决**
   - 帧级裁决：该帧走虚拟手柄还是键鼠映射；`handled` 标志位防双通道重复消费；通道切换前 neutral（抬摇杆/松扳机/按键清零），避免双通道残留互相抬键。
   - 降级策略：总线不可用 → 回退现有键鼠映射（对标 GV `fallback_send_input` 思路），而不是直接丢输入。
6. **门面与兼容**
   - 真 XUSB 设备出现后，游戏经系统 XInput 栈即可见；自研**不需要**自带 `XInput9_1_0.dll` 垫片——GV 那份垫片只是转发系统 XInput1_4，不参与手柄生成（§5.1）。老游戏目录代理投放属可选兼容项，首版不做。
7. **签名与权限边界**
   - ViGEmBus 本身 WHQL 签名可直接 redistribute；调用进程侧需评估管理员/ACL 要求（总线导入 `SeTokenIsAdmin`，§3.2）；自研宿主若以服务态运行，注意会话桌面隔离（对标键鼠 D10 结论：真设备不自动获得跨安全桌面注入权）。
8. **验证闭环**
   - 真机（按硬规则：被控端固定 MENGYAN 23108，严禁拿 LAN 本机当被控端）枚举设备管理器可见虚拟手柄；XInput 测试程序读到槽位；多帧连击 ≥3 次回归（按既有剪辑/输入回归惯例）；全量巡检界面显示。

### 6.3 自研与 GV 取向差异备忘（非缺陷，供决策）

| 项 | GV（样本/旧报告） | 自研现状 | 备注 |
|---|---|---|---|
| 虚拟设备类型 | 总线支持 XUSB360 + DS4；业务侧偏向 XUSB | 无虚拟设备，键鼠映射 | 首版建议只做 XUSB360 |
| 手柄 SDK 归属 | 宿主进程内 `vi_g_em_sdk.cpp` + `vi_g_em_helper.cpp` | 无对应模块 | C# 侧可封装 ViGEmClient 等价薄层 |
| 通道互斥 | `raw_control` 帧级互斥，先手柄后键鼠 | 单通道，无裁决 | 双后端（虚拟手柄 / 键鼠映射）落地时再补 |
| 震动回传 | 公开架构有反向通知通道；样本未定位 | 报文无下行震动字段 | 列入二期 |

---

## 7. 静态待验清单（需真机配对会话 / 调试器 / 公开头文件对照才能确认）

1. **总线符号链接名与设备接口 GUID**：`.rdata` 检出十余枚随机 16 字节 GUID（如 `0x14001DFE0` `0CBBB77F-6BCD-3018-0E53-0B0C0E0251E1`、`0x14001E548` `5CE3DED2-319E-3F56-F7A0-8F258ACB73C1`、`0x14001E558` `6453438F-8FD5-3659-B418-50B650E093DA`、`0x14001E5B0` `74DB783A-6A2D-3CD3-8CBD-8467AD952BBF` 等），各自角色（总线接口 / XUSB 目标 / DS4 目标 / 通知）未标注；需对照 ViGEmBus 开源头文件或调试器枚举结果核对。
2. **IOCTL 功能码全集**：§3.2 四枚疑似 CTL_CODE 表项的语义（打开总线 / 挂载目标 / 提交报告 / 拔出目标 / 震动通知）未解码；DMF IoctlHandler 分发表结构未逐反汇编。
3. **目标 VID/PID 与报告描述符**：样本只有 `USB\VID_%04X&PID_%04X` 格式串；XUSB / DS4 实际 VID/PID、HID 报告描述符、报告帧逐字段布局未还原（旧报告 §8 亦注明"未逐指令反汇编其 HID 描述符交换"）。
4. **`GameViewerServer.exe` 手柄编排**：`vi_g_em_sdk.cpp` / `vi_g_em_helper.cpp` 的句柄生命周期、目标类型选择、`raw_control` 裁决状态机、55 处 ViGEm 串簇上下文——大二进制本轮按规则未展开。
5. **DS4 分支启用情况**：`DS4U`/`DS4UA` 4CC 语义、`TargetMacAddress` 是否被 GV 业务使用、DS4 目标是否在产品中实际创建。
6. **`LKMDTel` 注册表键**：键路径与 `MaxReportSizeInMB` 参数的用途、默认值、是否为 GV 定制。
7. **`XInput9_1_0.dll` 部署形态**：投放位置、加载方、DSound 第四槽绑定对象、嵌入签名有效性；是否存在同名系统垫片被替换/旁路的情况。
8. **多目标与槽位**：并发虚拟手柄数上限、槽位编号分配、拔出后槽位回收。
9. **总线安装触发点**：会话建立时由谁调 INF 安装/复用已装总线（对照键鼠侧 `DriverHelper … ready` 流程）；ViGEmBus 是否随安装包预置还是按需下载。
10. **手柄通道降级实况**：总线缺失/被反作弊拦截时，GV 是否回退键鼠映射，回退日志与条件。

## 8. 引用既有报告索引

- `C:\Users\Lan\Doubao\chats\2026-12-11\new-chat-8\GameViewer-键鼠注入-逆向分析报告.md`
  - :48 被控端 host 职责（含 ViGEm 手柄）；:56 ViGEmBus.sys 条目；:60 输入模块源码路径串簇；:189 多源合并语义；:376 DriverHelper 命令行与互斥体；:403 手柄旁路对照与 `raw_control` 日志；:407 先手柄后键鼠互斥语义；:453 GUID 归属结论；:465 ViGEm 未展开边界；:508 助手串簇地址。
- `C:\Users\Lan\Doubao\chats\2026-12-10\new-chat-2\GameViewer_全模块分析.md`
  - :7 五个驱动总览；:43 ViGEmBus.sys 条目（系统已安装，配 XInput9_1_0 代理）；:65 手柄通道确证判定；:109-111 会话建立与驱动就绪流程。
