# P1-A · VHF 对标差距表（LanRemote ↔ GameViewer `uuycinput.sys`）

> 任务：基于已闭环的键鼠逆向报告，对照自研虚拟 HID 键鼠实现，按七要素逐项判定差距。
> 对标对象：网易 GameViewer 被控端内核驱动 `bin\drivers\uuycinput\uuycinput.sys`（KMDF + VHF，DriverVer 11/09/2026, 1.0.0.2）及其用户态编排 `GameViewerServer.exe`。
> 自研侧：`tools/VirtualHid/*`（自研 VHF 驱动 v2，C 代码）+ `src/LanRemote.Agent/Input/*`（C# 注入编排）。
> 日期：2026-12-12　范围：仅键鼠注入通道；虚拟屏/息屏/手柄/音频不在本表。

## 0. 阅读前必须先厘清的两条事实（避免把"代码里写了"当成"真机验证过"）

1. **自研 VHF 驱动 v2 已编译签名，但从未在真机加载过。**
   - 产物齐备：`tools/VirtualHid/pkg/` 内含 `LanRemoteVhid.sys` / `.cat` / `.inf` / `LanRemoteTest.cer`（自签测试证书）；源码 `tools/VirtualHid/VirtualHid.c`、`Public.h`。
   - 卡点（已记录在案，非本轮新结论）：Secure Boot = 1 需进 BIOS 关闭；`testsigning` 需重启生效；测试签名驱动可能被部分反作弊（ACE/EAC）拒跑；详见 `docs/虚拟HID键鼠-实现与验证.md` §八/§九、`docs/复盘与迭代计划-20261211.md`（"VHF 驱动已编译签名，从未加载；卡点是 Secure Boot=1"）、`docs/融合分批计划-自研迭代与对标逆向-20261211.md` D11 行。
   - 因此：**本表凡涉及自研 VHF 路径的"已实现"判定，证据等级最高只到"机制推断"（代码/描述符可直接引用），均未经过 PnP 枚举、HIDClass 接收、Raw Input 真机闭环验证。** 任何"设备是否真出现、hDevice 是否非 0、报告是否被游戏接收"的结论，本轮都只能标**未确认**。

2. **当前线上注入走的是 `mouse_event` / `keybd_event` 合成事件路径，与 VHF 路径分开陈述。**
   - 线上路径：`InputInjector.Send()` 调 `mouse_event` / `keybd_event`（`src/LanRemote.Agent/Input/InputInjector.cs:1118-1124`）；选择原因是被控端（MENGYAN，火绒 HIPS + ACE 共存）实测 `SendInput` 被 HIPS 钩子吞掉而老 API 绕开（同文件 `Send()` 注释 :1087-1100）。
   - VHF 路径是**备用能力位**：`InputInjector` 构造时 `VirtualHidDevice.TryOpen()`，打开成功才走 HID 报文；失败/表外按键/副屏绝对定位一律回退 MSG 路径（`InputInjector.cs:487-497`、`:683-693`、`:919`、`:959`、`:1004`）。驱动没装时这条回退是常态，不是异常。
   - 线上 MSG 路径产生的事件在 Raw Input 里 `hDevice=0x0`、带注入标记，这是 D11 的既有事实（`docs/虚拟HID键鼠-实现与验证.md` §二，被控端实测表）。

> 证据等级三档：**确证**（代码/报告可直接引用，含运行时观测或静态反汇编直接证据）；**机制推断**（由实现代码/描述符推断，未动态验证）；**未确认**（缺样本/未加载验证，本轮不下结论）。

## 1. 七要素对照主表

| # | 要素 | GameViewer（uuycinput）机制（报告章节/地址/串簇） | 自研现状（源码文件:行） | 差距判定 | 可借鉴点 | 证据等级 |
|---|---|---|---|---|---|---|
| 1 | **真设备**：是否注册为真实 HID 设备（VHF 三集合），而非 `mouse_event`/`keybd_event` 合成事件 | VHF 在内核"长出"真实复合 HID：`ROOT\SYSTEM\0001` 下 raw PDO + VHF 父设备，枚举为 COL01 "HID Keyboard Device"、COL02 HID-compliant mouse（相对）、COL03 HID-compliant mouse（绝对，挂 `uuycinputmf` 上层过滤）；真实 VID `0x5E2A` / PID `0x71B4`，真实 HIDClass 栈。游戏经 RawInput/DirectInput/反作弊读到的是硬件报告。报告 §2（设备树实测）、§3.1（`VHF_CONFIG` 填充 `0x140009CA8`/`0x14000A898`）、§6.1；GUID `{C0B7A4F1-…}`（raw PDO）/`{A2D9E4C7-…}`（注入接口） | 代码层同构：`WdfDeviceCreate` → `VhfCreate`/`VhfStart` 注册三集合，VID `0x1F3B` / PID `0x0A01` / Version `0x0100`（`tools/VirtualHid/VirtualHid.c:494-547`；VID/PID :528-530）；报告描述符三集合键盘/相对鼠标/绝对鼠标（:51-161）。**但驱动从未加载**，线上仍是 MSG 合成路径（`InputInjector.cs:1118-1124`）；VHF 分支是否真在系统里长出设备节点，未确认 | **简化**（VHF 真设备结构在代码层已具备；未真机验证；线上 MSG 路径对本要素为**缺失**） | 对标 §3.1 的设备模型：raw PDO 承载用户态写入通道，VHF 子设备承载 HID 上报；二者分离。自研当前只有一个符号链接 `\\DosDevices\\LanRemoteVhid`（`Public.h:15`），未做 raw PDO/注入接口 GUID 的双层设备模型 | 自研结构：**机制推断**；GV 侧：**确证**（运行时 PnP 枚举 + 静态反汇编）；自研设备是否出现：**未确认** |
| 2 | **原生报告**：是否走原生 HID 报告（Report ID / 输入报告），报告布局与字段 | 三集合原生输入报告，`VhfReadReportSubmit` 提交；RID1 键盘 9B（修饰键位图 1 + 保留 1 + 6 usage，6KRO Array）、RID2 相对鼠标 8B（按键 1 + int16 X + int16 Y + Wheel + AC Pan）、RID3 绝对鼠标 6B（按键 1 + uint16 X + uint16 Y）。用户态 `WriteFile(hDeviceInterface, report, 9|8|6, &written)`，短写视为失败。报告 §3.2（描述符 185B，文件偏移 0x5E80 / VA `0x140007080`）、§3.3（`EvtIoWrite` `0x140001000`）、§4.2（`VhidTransport::write` `0x140E03D80`）、§6.2 | 报告布局对齐：RID1 9B / RID2 8B / RID3 8B（`tools/VirtualHid/Public.h:25-32`）；描述符键盘集合（`VirtualHid.c:52-76`）、相对鼠标（:78-118）、绝对鼠标（:120-160）；用户态 `KeyReport`/`MouseRelative`/`MouseAbsolute` 按 ID 拼整条报文并 `WriteFile`（`src/LanRemote.Agent/Input/Hid/VirtualHidDevice.cs:79-138`，写盘 :140-150）。驱动入口校验长度与 Report ID 匹配，非法长度直接 `STATUS_INVALID_PARAMETER`（`VirtualHid.c:315-323`）。差异：自研 RID3 为 8B（带 Wheel/HWheel 两字节），GV RID3 为 6B（无滚轮）；自研 RID2 滚轮/横滚字段与 GV 同位 | **已实现（代码层）**；真机是否被 HIDClass 按描述符接收、报文布局是否一致通过自检，未确认 | 借鉴 §4.3 的**布局自检**：`queryRelativeMouseReportBytes`（`0x140DFF260`）上线前打开 HID 集合读 `InputReportByteLength`，不符即关闭通道并降级 SendInput，防止驱动/用户态错版把系统键盘搞乱。自研当前无此一致性探针（仅有 `IOCTL_LANREMOTE_VHID_STATS` 计数，`VirtualHid.c:397-424`） | **机制推断**（代码/描述符可引用，未加载验证）；GV 侧：**确证** |
| 3 | **int16 位移**：相对位移是否 16 位有符号整数（负方向、全量程），而非字节截断 | RID2 X/Y 为 **int16，逻辑范围 −32767..32767**，描述符 `16 01 80 26 FF 7F`；校验器排除 −32768（`cmp …,0xFFFF8001`，`ValidateReport` `0x140001D30`）；Wheel/Pan 为 int8 ±127。报告 §3.2 表、§3.5（`relative_delta`/`relative_wheel`）、§6.3。高 DPI/8000Hz 鼠标一帧聚合位移可单条承载，不被 `mouse_event` 截断量化 | 描述符同为 int16：`16 01 80 26 FF 7F 75 10 95 02`（`VirtualHid.c:99-103`）；结构体 `SHORT X/Y`（`Public.h:64-70`）；驱动侧 `VhidReadI16`/`VhidWriteI16`/`VhidClamp16`（±32767）（`VirtualHid.c:178-198`、合并处 :219-223）；用户态两字节小端写回（`VirtualHidDevice.cs:106-109`），注入侧 clamp ±32767（`InputInjector.cs:931-932`）。负方向由 `SHORT` 解析与小端拼装保证，未见字节截断路径 | **已实现（代码层）**；真机量程/负方向是否正确送达游戏，未确认 | 借鉴 §3.5 的**越界值校验**：对 −32768、Wheel −128、按键高位 `&0xE0` 做语义非法拦截。自研驱动目前只校验长度/Report ID，未做 usage 合法性、按键高位、坐标范围等语义校验（`VirtualHid.c:315-323`） | **机制推断**；GV 侧：**确证** |
| 4 | **多源合并**：多输入源（键鼠/多会话/队列）是否在驱动侧合并、去重、排队门控 | 驱动按**每个打开句柄**维护独立状态（修饰键、6 usage、relButtons、absButtons），链表串起全部活跃句柄（`devCtx+0x68`）；键盘：修饰键按位 OR + 6 槽去重合并，超 6 个丢弃并 `keyboard union exceeds 6 keys, extra usages dropped`；鼠标：按键字节逐句柄 OR，位移/坐标取本次报告。多路来源（多观看者/本机回放/手柄映射同在线）不会互相抬键。报告 §3.4（键盘 union `0x1400019D4`、绝对 `0x140001B08`、相对 `0x140001B74`）、§6.4 | **无驱动侧多句柄/多会话状态合并。** 驱动仅做单队列 + 队尾相对位移合并：按键一致、新报文无滚轮、队尾同为 RID2 时累加 dx/dy 并 clamp（`VirtualHid.c:209-227`）；队列 64 槽，满则丢最旧并计 `Dropped`（:229-232）。用户态 `InputDispatcher` 队尾合并：绝对移动只留最新、相对移动累加位移，离散动作（按下/抬起/滚轮）原样保序（`InputDispatcher.cs:160-186`）。文档自述："单会话单设备，不做合并；远控同一时刻只有一个操作者"（`docs/虚拟HID键鼠-实现与验证.md` §四） | **缺失**（多源合并层）；仅存在单源队尾位移合并（**简化**） | 若未来做多人协同/多路映射，再对标 §3.4 做句柄状态链表 + OR/去重；当前单操作者场景下不必上这层状态机（自研文档已显式取舍）。可借鉴的是"按键 OR 不互相抬"的语义，避免 A 按住、B 松开时把 A 的键抬起 | 自研：**确证**（代码可读，合并层明确缺失）；GV 侧：**确证**（静态反汇编） |
| 5 | **状态守恒**：按键/修饰键/相对位移状态是否守恒（关闭即释放、切换前抬中性态、失败回滚，不残留粘键） | 四层兜底：① 报告提交失败回滚该句柄刚写入状态（§3.3）；② `EvtFileClose` 关闭即释放：句柄 `closed=1`，重算 union 抬键、鼠标位移 0 按键清零、坐标不变按键清零，日志 `release on close …`（§3.6，`0x1400015D8`）；③ 后端切换前必须 neutral，鼠标未回中性态拒切（`mouse_neutral_partial residue=`），键盘残留可容忍降级（§4.4）；④ `neutral_rebroadcast path=system` 切换后向系统重播全抬起。另有句柄归属校验（`fileCtx->devCtx != devCtx` 拒）。报告 §3.3、§3.6、§4.4、§6.5 | 用户态有一次性清理：维护 `_hidKeys`/`_hidModifiers`/`_hidButtons`（`InputInjector.cs:316-319`）；`ReleaseSystemModifiers()` 清空上述状态并补发全抬起键盘/相对/绝对报告（:717-739）；会话结束 `Dispose()` 释放设备句柄（:765-769）；MSG 路径修饰键扫描码补发 key-up（:741-761）。**驱动侧缺失三层**：无文件对象上下文/句柄归属校验（`VhidEvtFileCreate` 空实现，`VirtualHid.c:437-447`）；无关闭即释放回调（无 `EvtFileClose` 类处理）；`VhfReadReportSubmit` 失败只计 `Dropped`，无状态回滚（`VirtualHid.c:261-267`）；无后端切换前 neutral 检查与重播 | **简化**（用户态有会话级清理与释放；缺驱动侧关闭即释放/失败回滚/切换中性态） | 对标 §3.6 实现句柄关闭释放：进程退出/句柄关闭时重算并集、按键清零、位移 0，避免迟到写把键按住不放；对标 §3.3 做提交失败回滚；对标 §4.4 在任何后端动作前加 neutral 判定（残留键/按键位图），不达标不切 | 自研：**确证**（缺失点代码可读）+ **机制推断**（用户态清理在真机是否够，未验证）；GV 侧：**确证**（静态反汇编；运行时闭环报告 §7 自述未做） |
| 6 | **后端热切**：用户态/内核后端能否运行时切换（双后端热切），切换前如何保证 neutral | `SwitchingInputInjector` 双后端 `vhid ⇄ send_input`，状态机完整串簇：`input_backend_initialized backend=send_input`（默认从 SendInput 起步）、`input_backend_transition from=… to=vhid reason=probe_available`、`to=send_input reason=release_all_failed`、`reason=mouse_neutral_partial residue=`（拒切）、`reason=keyboard_neutral_partial residue=`（容忍降级）、`neutral_rebroadcast`。切换前清中性态是硬性前提；驱动不可用即回落 SendInput。报告 §4.4（RTTI `.?AVSwitchingInputInjector@…`，串簇 `0x1417E7000-0x1417E8208`）、§6.5 | **无运行时热切编排。** 后端在 `InputInjector` 构造时 `VirtualHidDevice.TryOpen()` 一次性决定，`Backend` 为只读属性（`InputInjector.cs:333-346`）；HID 分支逐条失败后回退 MSG（:487-497、:683-693），但不存在"探测→升级/降级"状态机、无切换前 neutral 检查、无重播全抬起；`LANREMOTE_NO_VHID=1` 仅启动期强制走老路径（`VirtualHidDevice.cs:49-52`） | **缺失**（双后端热切）；仅有逐条失败回退（**简化**） | 对标 §4.4 状态机：启动默认安全后端（MSG），探测驱动可用后再升级 vhid；任一侧清不干净则降级；切换前必须 neutral。自研当前回退是"单条事件失败就落 MSG"，粒度细但缺全局后端状态与残留治理 | **确证**（代码可读）；GV 侧：**确证**（RTTI/字符串静态） |
| 7 | **验签闸门**：写入是否带签名校验（ECDSA/P521 等）闸门，未通过签名的请求被拒 | 每次 `EvtDeviceFileCreate` 走 `NeSigVerify`（`0x14000A0B4`）：`SeLocateProcessImageName` 取调用进程映像路径 → 打开同名 `<exe>.sig`（容器：前 4 字节小端签名长度，上限 0x3FFF）→ 映像全字节 SHA-512（0x10000 分块，`0x14000A454`）→ `BCryptImportKeyPair` 硬编码 0x8C 字节 ECDSA-P521 公钥 → `BCryptVerifySignature`；失败 `STATUS_ACCESS_DENIED(0xC0000022)`，日志 `open DENIED/GRANTED`。目录内仅 `GameViewerServer.exe.sig` 一份 .sig；叠加 INF 设备 ACL `D:P(A;;GA;;;SY)(A;;GA;;;BA)` 双层。报告 §3.7、§3.9；全模块分析 §4（白名单/ACL） | **无签名校验闸门。** 驱动仅设 SDDL `D:P(A;;GA;;;SY)(A;;GA;;;BA)`（SYSTEM/Administrators），`VirtualHid.c:476`（字符串）、`:480`（`WdfDeviceInitAssignSDDLString`）；源码 grep 无 BCrypt 验签/公钥/`.sig` 读取逻辑，用户态无对应机制。文档自述："现阶段只允许 SYSTEM 和管理员打开设备；验签是发布前要补的"（`docs/虚拟HID键鼠-实现与验证.md` §四、§十-2） | **缺失**（验签闸门）；仅有 ACL 粗粒度访问控制（**简化**） | 若产品化对外发布，对标 §3.7：内核 open 时对调用者映像做 ECDSA（P-521/P-256）+ 哈希验签，只有签名过的官方 host 能打开注入通道；ACL 只能挡普通用户，挡不住同权限下任意进程灌事件 | 自研：**确证**（grep + 文档自述）；GV 侧：**确证**（静态反汇编；实测未提权 + 无签名 CreateFile 全 err=5，报告 §7 实验 4） |

### 1.1 判定一览（按七要素汇总）

| 要素 | 判定 | 一句话说明 |
|---|---|---|
| 1. 真设备 | **简化** | VHF 三集合结构代码层已具备；驱动从未加载，线上 MSG 路径对本要素为缺失 |
| 2. 原生报告 | **已实现（代码层）** | RID1/2/3 布局与描述符齐备；未真机验证 HIDClass 接收与布局自检 |
| 3. int16 位移 | **已实现（代码层）** | 描述符/结构体/拼装/clamp 均为 int16 ±32767；真机量程未验证 |
| 4. 多源合并 | **缺失**（仅单源队尾位移合并，简化） | 无句柄链表、无跨源按键 OR/去重；单操作者场景显式取舍 |
| 5. 状态守恒 | **简化** | 用户态会话级清理在；驱动侧关闭即释放/失败回滚/切换中性态三层缺失 |
| 6. 后端热切 | **缺失**（仅逐条失败回退，简化） | 无 vhid ⇄ MSG 运行时状态机与切换前 neutral 判定 |
| 7. 验签闸门 | **缺失**（仅 ACL，简化） | 无 ECDSA/哈希验签，只有 SYSTEM/管理员 SDDL |

> 口径提醒：要素 2、3 的"已实现"仅限**代码/描述符层**；在驱动完成真机加载闭环前，不得对外表述为"游戏内可用 Raw Input 真设备输入"。

## 2. 与 GameViewer 设计取向的已记录差异（非缺陷，供决策参考）

| 项 | GameViewer | LanRemote 自研 | 自研取舍理由（出自实现文档） |
|---|---|---|---|
| 相对鼠标增量 | int16 ±32767（与自研一致） | int16 ±32767 | 快速甩枪/转头避免 8 位截断台阶 |
| 绝对鼠标长度 | 6B，无滚轮 | 8B，带 Wheel/HWheel | 桌面滚动不必切回消息注入；避免相对设备报"按键抬起"顶掉绝对设备按住的键 |
| 多句柄合并 | 修饰键 OR + 6 槽去重 + 超限打日志 | 不做合并 | 单会话单操作者，少一层状态机就少一处粘键源 |
| 上报入口 | 仅 `IRP_MJ_WRITE` | `IRP_MJ_WRITE` + `IOCTL_SUBMIT` | IOCTL 留给探针/老调用方；两条入口最终拼同一整条报文入队（`VirtualHid.c:381-391`） |
| 写入白名单 | `<exe>.sig` + ECDSA-P521 验签 | SDDL 限 SYSTEM/管理员 | 验签列为发布前补项 |
| 设备集合 | 键盘 / 相对鼠标 / 绝对鼠标（报告 §2 设备树；触摸走 `InjectTouchInput` 旁路，§4.8，不在 VHF 三集合内） | 同左三集合 | 与对标报告口径一致；任务简报中"鼠标/键盘/触摸屏"的表述，对应到本报告即键盘/相对鼠标/绝对鼠标，触摸通道另列 |

## 3. 对照自研卡点（为 D0-1 范围决策提供事实材料）

### 3.1 D10 · UAC 安全桌面点击被系统按设计丢弃

- **现状**：安全桌面（Winlogon）下本进程注入被 OS 设计性拦截；自研走一次性子进程 `SecureInputAgent` 绑 Winlogon + 界面自动化触发按钮（`InputInjector.cs:441-464`、`TryForwardToSecureAgent` :626-662）；SYSTEM 身份只解决"看得到"，不解决"点得动"。
- **对标事实**：GameViewer 的 VHF 通道同样运行在被控端会话上下文；其注入线程经 `OpenInputDesktop`/`SetThreadDesktop` 切到目标桌面（报告 §4.5，`switch_desktop=` 字段、`input_desktop_switch` 串簇），双队列 `keyboard`/`no_interrept` 覆盖锁屏/UAC/多桌面/RDP 会话。**即：真 HID 设备并不自动获得跨安全桌面注入权**——D10 的根因是安全桌面的会话/桌面隔离，不是"合成事件 vs 真设备"单一因素。
- **差距表关联**：要素 5（状态守恒）、要素 6（后端热切）。即便自研 VHF 加载成功，UAC 桌面下仍需独立的桌面切换/代理机制；VHF 本身不替代 D10 的解法。
- **决策含义**：D10 不能靠"把 VHF 驱动装上"自动关闭；要么做内核/服务态跨桌面注入链路（成本与签名门槛同 D11），要么写入"明确不支持"并给出替代方案（`PromptOnSecureDesktop=0` 代价说明、计划任务预置提权等）。

### 3.2 D11 · 游戏内注入不可见（Raw Input `hDevice=0`、带 injected 标记）

- **现状**：线上 MSG/SendInput/合成指针路径在 Raw Input 里 `hDevice=0x0`（`docs/虚拟HID键鼠-实现与验证.md` §二被控端实测表）；游戏按设备句柄/injected 标记过滤后视角不动。自研 VHF v2 是为消除该缺口设计的唯一软件路线，但驱动未加载，D11 仍未闭环。
- **对标事实**：GameViewer 闭环成立的前提是七要素同时到位（报告 §6）：真设备 + 原生报告 + int16 位移 + 多源合并 + 状态守恒 + 后端热切 + 签名锁死；其中**要素 1/2/3 是"游戏能读到真设备报告"的必要条件**，要素 4/5/6 是"稳定不粘键、可降级"的支撑，要素 7 是产品化护城河。
- **差距表关联**：要素 1、2、3 代码层已就位；要素 4/5/6/7 在单操作者桌面远控场景下属可后置项。**真机加载闭环前，D11 维持"未解决"。**
- **决策含义**：若 D0-1 判定"游戏内输入在范围"，事实材料是：自研 VHF 代码与 GV 架构同构度较高，剩余硬卡点是签名/加载环境（Secure Boot、测试签名水印、ACE 兼容性），而非协议/描述符设计；产品化需 EV 证书 + 微软 attestation 签名（不可逆投入，见 `docs/融合分批计划-自研迭代与对标逆向-20261211.md` D0-1 表）。若判定"不在范围"，VHF 代码保留能力位与回退，不排期加载。

### 3.3 I1-3 · 就绪窗口丢输入与残留治理

- **就绪窗口**：编码器/会话就绪前到达的输入如何排队/回执，自研当前在 `InputDispatcher` 队列内合并与保序（`InputDispatcher.cs:117-157`、:160-186），但后端尚未就绪时的门控策略未对齐 GV 的"切换前 neutral、探测通过再升级"。
- **残留治理**：自研已有 `ReleaseSystemModifiers()`（会话开始/结束各一次）与 `_hidRelative` 粘滞模式锁定（`InputInjector.cs:319`、:717-739、:943-957）；对照 GV 四层兜底（失败回滚 / 关闭即释放 / 切换 neutral / 重播全抬起，见要素 5），缺口在驱动侧与后端切换侧。
- **建议落点**（对应 I1-3，不代做决策）：① 就绪窗口内输入排队/回执策略对齐 GV 后端切换前 neutral 思路；② 补按键残留/粘键治理：失败回滚、关闭即释放、切换前抬中性态；③ 按 D0-1 结论落地 D10/D11：做驱动则排加载验证闭环，不做则写边界与替代方案。

### 3.4 给 D0-1（做不做内核驱动）的事实清单

| 事实项 | 结论 | 证据 |
|---|---|---|
| 自研 VHF 与 GV 架构同构度 | 高：三集合描述符、int16 相对位移、VHF ready 门控、顺序队列、自旋锁保护、队尾位移合并均已实现 | `VirtualHid.c` 全文；`Public.h` |
| 代码层仍缺的机制 | 多源句柄合并、驱动侧关闭即释放/失败回滚、后端热切状态机、验签闸门、报告语义校验、布局自检 | 本表要素 4/5/6/7 及对应源码行 |
| 真机验证缺口 | 驱动从未加载；设备是否出现、hDevice 是否非 0、报告是否被游戏接收、延迟与丢包率，全部未测 | `docs/虚拟HID键鼠-实现与验证.md` §八；复盘 12-11 |
| 外部硬卡点 | Secure Boot=1、测试签名水印、ACE/EAC 对测试模式环境的拒跑；正式化需 EV 证书 + 微软证明签名 | 融合计划 D0-1 表；实现文档 §九 |
| GV 侧未闭环项 | GV 自身也未做"报告写入后游戏是否收到"的真机闭环（通道要求匹配 .sig，报告 §7 自述）；其驱动文件日志本机不存在，部分结论为静态证据 | 键鼠报告 §7、§3.8 |

## 4. 未确认项清单与下一步建议

### 4.1 未确认项（本轮不下结论）

1. **自研 VHF 设备真机可见性**：驱动在 MENGYAN（23108）关闭 Secure Boot / 开启测试签名并重启后，`Get-PnpDevice` 是否出现 `Root\LanRemoteVhid` 及三集合 HID 节点；VID/PID/描述符是否被 HIDClass 正常加载。
2. **自研 HID 报告真机落点**：Raw Input 事件 `hDevice` 是否非 0、是否相对位移、按键/修饰键是否正确送达；游戏（UE4《鸣潮》类）内视角/开火是否生效。
3. **自研驱动侧状态守恒真机表现**：句柄关闭/进程退出后是否残留粘键；`VhfReadReportSubmit` 失败路径在真机是否出现、影响面多大。
4. **自研 int16 量程真机正确性**：快速甩动下 −32767..32767 全量程与负方向是否完整送达（代码层已保证，未动态验证）。
5. **GV 侧运行时闭环**：`open GRANTED` / `vhid_write write_result=1` 两条取证串需在正常配对会话里用 DebugView 抓取；报告 §7 已标注本轮未做。
6. **大模块静态待验清单**（本轮按边界不反汇编）：`streamer.dll`(20MB)、`nemu-api.dll`(10.5MB)、`remote-nemu-api.dll`(4.9MB)、`GameViewerServer.exe`(34MB)；MuMu 云机桥输入是否走同一 VHF 通道、`gvinput` 新驱动梯队（样本缺失）均未展开。

### 4.2 下一步建议（按依赖排序）

1. **先定 D0-1 范围**：本表 §3.4 事实清单 + 测试签名/EV 证书成本与 ACE 兼容性事实，供"游戏内/UAC 输入是否在产品范围"决策；决策前不排期驱动加载改造。
2. **若在范围**：在 MENGYAN（固定被控端，严禁拿 LAN 本机自测）做 VHF 加载闭环：关 Secure Boot → 测试签名 → 重启 → 跑 `tools/InjectProbe` 核对钩子/RawInput/窗口消息计数与 `hDevice`，再进游戏实测；补齐要素 2 的布局自检探针、要素 5 的关闭即释放/失败回滚。
3. **若不在范围**：保留 VHF 代码能力位与 MSG 回退路径；输入迭代只做桌面与管理员窗口；D10/D11 写入"明确不支持"清单并附替代方案与代价说明。
4. **可后置的对标项**（不阻塞 D11 主路径）：多源句柄合并（仅多人协同需要）、双后端热切状态机、ECDSA 验签闸门（发布前）、报告语义校验器（usage/按键高位/坐标范围）。
5. **证据补强**：GV 侧待配对会话抓 `open GRANTED`/`vhid_write` 日志；大 DLL 留待后续批次按需展开，本轮不反汇编。

## 5. 引用材料

- 既有逆向报告（只读引用）：
  - `C:\Users\Lan\Doubao\chats\2026-12-11\new-chat-8\GameViewer-键鼠注入-逆向分析报告.md`（§2 设备树、§3.1-3.7 内核层、§4.2-4.5 用户态、§6 七要素、§7 复现记录、§9 地址表）
  - `C:\Users\Lan\Doubao\chats\2026-12-11\new-chat-8\GameViewer-虚拟屏与隐私屏-逆向分析.md`（本轮仅参照驱动形态/ACL 口径，未引输入机制）
  - `C:\Users\Lan\Doubao\chats\2026-12-10\new-chat-2\GameViewer_全模块分析.md`（§2 驱动层、§4 权限与安全机制）
- 自研实现与验证文档：`docs/虚拟HID键鼠-实现与验证.md`、`docs/复盘与迭代计划-20261211.md`、`docs/融合分批计划-自研迭代与对标逆向-20261211.md`（D10/D11/I1-3/D0-1）
- 自研源码：`tools/VirtualHid/VirtualHid.c`、`tools/VirtualHid/Public.h`、`src/LanRemote.Agent/Input/Hid/VirtualHidDevice.cs`、`src/LanRemote.Agent/Input/Hid/HidKeyMap.cs`、`src/LanRemote.Agent/Input/InputInjector.cs`、`src/LanRemote.Agent/Input/InputDispatcher.cs`

### 边界声明

- 样本目录 `D:\ProgramFiles\GameViewer\bin\` 只读，本轮未修改/删除/重命名任何文件；未反汇编上述大体积 DLL/EXE。
- 本轮未改自研代码，未执行 git 提交命令；未提取他人账号/设备/会话数据。
