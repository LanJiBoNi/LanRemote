# 虚拟 HID 键鼠：实现与验证（2026-12-10）

对标对象：网易 GameViewer（`uuycinput.sys`，内核 VHF 虚拟 HID 复合设备 + 用户态 WriteFile 上报）。
本文只讲 LanRemote 这一侧怎么落地的：为什么必须走设备层、报文长什么样、驱动里躲开了哪四个坑、性能预算、怎么装怎么验、哪些情况仍然不行。

---

## 一、一句话结论

现在键鼠走的是 `mouse_event` / `keybd_event`（作者保留这个选择是因为被控机上火绒 HIPS 会吞掉 `SendInput`）。**这两个 API 产生的是"消息层事件"，永远进不了 Raw Input 设备栈**，所以读 Raw Input / DirectInput 的游戏（UE4 的《鸣潮》）视角纹丝不动。

修法就是照 GameViewer 抄：**在内核用 VHF 建一台真正的复合 HID 设备，用户态把拼好的 HID 报文直接 `WriteFile` 进去，驱动里 `VhfReadReportSubmit` 上报**。这条链上产生的事件在系统看来跟插了一个真鼠标真键盘没有区别——不存在"注入标记"，也不存在 `hDevice=0`。

---

## 二、为什么必须走设备层（被控端实测，不是推测）

`tools/InjectProbe` 同时挂低级钩子（`WH_MOUSE_LL`/`WH_KEYBOARD_LL`）+ Raw Input（`RIDEV_INPUTSINK`），逐步对比每种注入方式的落点。

**被控端（MENGYAN，火绒 + ACE 都在跑，Windows 11）实测**：

| 方式 | API 返回 | 低级钩子（含 injected） | Raw Input | 事件里的设备句柄 | 窗口消息 |
|---|---|---|---|---|---|
| `mouse_event` | ok | 4（4） | 4 | **hDevice=0x0** | 1 |
| `SendInput`（鼠标） | ok | 4（4） | 4 | **hDevice=0x0** | 1 |
| `SendInput`（键盘） | ok | 0 | 2 | hDevice=0x0 | 1 |
| `InjectTouchInput` | 失败 err=87 | 0 | 0 | — | 0 |
| `InjectSyntheticPointerInput`（Touch） | ok | 4（4） | 2 | **hDevice=0x0**，flags=0x03，坐标 32768 | 1 |
| `InjectSyntheticPointerInput`（Pen） | ok | 4（4） | 2 | **hDevice=0x0**，flags=0x03，坐标 32768 | 1 |
| 虚拟 HID 驱动（未装） | 打开设备失败 err=2 | — | — | — | — |

原始日志（`mouse_event` 一轮）：

```
[HOOK:mouse_event] MOVE injected=1 pt=(1280,800) extra=0x0
[RAW:mouse_event]  MOUSE hDevice=0x0 flags=0x01 last=(32780,32787)   ← 绝对
[RAW:mouse_event]  MOUSE hDevice=0x0 flags=0x00 last=(40,24)         ← 相对
[WIN:mouse_event]  LBUTTONDOWN 送达本窗口
```

三个关键读法：

- **注入事件确实进了 Raw Input，但 `hDevice=0x0`。** 这是整件事的核心：事件有，设备没有。游戏拿不到"哪只鼠标在动"，按设备句柄或 injected 标记过滤时直接被丢掉。**注意：这不是"反作弊吞了输入"**——如果被吞，钩子层连计数都不会有，窗口也收不到消息；这里窗口收到了 `LBUTTONDOWN`，说明注入 API 本身生效，只在游戏里失效。
- **所有用户态注入路径都拿不到设备身份。** `mouse_event`、`SendInput`、`InjectSyntheticPointerInput` 全是 `hDevice=0x0`；后者还额外带绝对坐标 `32768` 和 `flags=0x03`（绝对 + 虚拟桌面）。这就是为什么在桌面上点点点都正常、一进游戏视角就不动。
- **两台机器的计数不完全一样**（LAN 上 `mouse_event` 的 Raw Input 计 0，被控端计 4），差异还没定位，可能和注入时前台窗口状态有关；但两台机器的共同硬伤一致——注入事件没有设备身份。所以验收标准不能用"Raw Input 有没有计数"，必须用"**`hDevice` 是否非 0、是否为相对位移**"（`tools/RawInputTarget` 就是按这个口径判的）。

据此，纯软件路线只剩自研 VHF 一条（硬件 HID/CH9329 已被否决，开源 Interception 会被 ACE/EAC 认出来）。反过来也说明复刻 GameViewer 是成立的：它的 VHF 设备给游戏的是真 `hDevice`，所以《鸣潮》照单全收。

---

## 三、数据流

```
控制端 MainWindow（Raw Input 采集，4ms 一拍 ≈250Hz）
        │  MouseAction.MoveRelative / Down / Up / Wheel  +  KeyEvent
        ▼
被控端 InputDispatcher（队尾合并：绝对移动只留最新，相对移动累加）
        ▼
InputInjector.InjectMouse / InjectKey
        ├─ HID 可用 → VirtualHidDevice.MouseRelative / MouseAbsolute / KeyReport
        │                │ WriteFile(\\.\LanRemoteVhid, [ReportId][数据...])
        │                ▼
        │            LanRemoteVhid.sys（KMDF）
        │                │ EvtIoWrite → 入 64 槽队列（相对位移合并）
        │                │ EvtVhfReadyForNextReadReport 放行 → VhfReadReportSubmit
        │                ▼
        │            系统 HID 栈 → Raw Input / DirectInput / 消息，游戏拿到"真设备"事件
        └─ HID 不可用 / 表外按键 / 副屏绝对定位 → 老路径 mouse_event / keybd_event
```

回退链是有意的：**没装驱动 ≠ 键鼠不能用**。HID 分支失败一律返回 false，落到原来的消息注入，桌面远控体验不变。

---

## 四、报文格式（与 GameViewer 逐项对照）

一台设备、三个 Top-Level Collection，VID `0x1F3B` / PID `0x0A01` / Version `0x0100`。

| Collection | Report ID | 总长（含 ID） | 字段 |
|---|---|---|---|
| 键盘 | 1 | 9 B | `modifiers`(1) + 保留(1) + `keys[6]`(6) |
| 相对鼠标 | 2 | 8 B | `buttons`(1) + `int16 dx` + `int16 dy` + `int8 wheel` + `int8 hwheel` |
| 绝对鼠标 | 3 | 8 B | `buttons`(1) + `uint16 x` + `uint16 y` + `int8 wheel` + `int8 hwheel` |

按键位：`0x01` 左 / `0x02` 右 / `0x04` 中 / `0x08` X1 / `0x10` X2。修饰键位图：`0x01` LCtrl、`0x02` LShift、`0x04` LAlt、`0x08` LWin、`0x10` RCtrl、`0x20` RShift、`0x40` RAlt、`0x80` RWin（HID usage `0xE0~0xE7`）。
绝对坐标 `0..32767`，映射到**主显示器**客户区，中心值 16383。

和 GameViewer 的差异（有意为之）：

| 项 | GameViewer（逆向结论） | LanRemote 现在 | 为什么 |
|---|---|---|---|
| 相对鼠标增量 | `int8`（±127） | **`int16`（±32767）** | 快速甩枪/转头时 8 位会被截断成台阶，手感发飘；16 位一次到位 |
| 绝对鼠标 | 6 B，无滚轮 | **8 B，带滚轮/横滚** | 桌面上滚动不再需要切回消息注入 |
| 多句柄合并 | 修饰键 OR + 6 槽去重 + 超限打日志 | 单会话单设备，不做合并 | 远控同一时刻只有一个操作者；少一层状态机就少一处粘键源 |
| 上报入口 | 只有 `IRP_MJ_WRITE` | `IRP_MJ_WRITE` + `IOCTL_SUBMIT` | 写整条报文（最少一次拷贝）为主，IOCTL 留给探针/老调用方 |
| 白名单 | `<exe>.sig` + ECDSA P-521 验签 | SDDL `D:P(A;;GA;;;SY)(A;;GA;;;BA)` | 现阶段只允许 SYSTEM 和管理员打开设备；验签是发布前要补的 |

---

## 五、驱动里躲开的四个坑

v1 骨架只有"收报文 → 上报"，真跑起来会大量丢事件。v2 逐个补：

| # | 坑 | 不修的后果 | v2 做法 |
|---|---|---|---|
| 1 | **没有 ready 门控** | VHF 同一时刻只允许挂一条 read report，不等就提交 → 报文被静默丢弃，表现是"鼠标卡顿、键盘漏字" | 实现 `EvtVhfReadyForNextReadReport`，收到 ready 才出队提交；没 ready 就攒在队列里 |
| 2 | **并发队列乱序** | 默认 `WdfIoQueueDispatchParallel`，"移动"和"按下"会换序 → 点击落在旧坐标上（窗口外） | 队列改 `WdfIoQueueDispatchSequential`，同一设备对象上的报文严格按到达顺序处理 |
| 3 | **无串行化** | ready 回调可能跑在 `DISPATCH_LEVEL`，和 `EvtIoWrite` 抢同一个队列 → 链表损坏 / 蓝屏 | `WDFSPINLOCK` 保护队列（**不能用 waitlock**，`DISPATCH_LEVEL` 上等锁直接 BSOD） |
| 4 | **移动报文堆积** | 250Hz 相对移动 + 游戏掉帧时，队列塞满旧位移 → 光标"追尾"，松手后还在飘 | 队列满/待提交时，把**待发的相对位移合并**成一条（dx/dy 相加、按键位取最新、滚轮保留） |

另外两条工程约束：

- 报文长度非法（`Length` 与 Report ID 不匹配）直接 `STATUS_INVALID_PARAMETER` 退回，不让畸形数据进 HID 栈。
- `IOCTL_LANREMOTE_VHID_STATS` 暴露 `Submitted / Dropped / Merged / Queued / Ready`，出问题先看这几个数：`Dropped` 涨说明门控或队列不够，`Merged` 涨说明移动报文堆积（正常高负载下会涨）。

---

## 六、用户态三块

| 文件 | 职责 | 要点 |
|---|---|---|
| `Input/Hid/VirtualHidDevice.cs` | 设备出口 | `CreateFileW("\\.\LanRemoteVhid")` 一次打开；复用 9 字节缓冲区零分配；`KeyReport` / `MouseRelative` / `MouseAbsolute` / `TryGetStats`；打开失败返回原因字符串（写日志用） |
| `Input/Hid/HidKeyMap.cs` | 扫描码 → HID usage | Set 1 扫描码 + 扩展位全覆盖（除多媒体键），修饰键单独进位图；表外按键返回 false → 回退老路径 |
| `Input/InputInjector.cs` | 策略 | 构造时 `TryOpen()`，日志写「输入后端：内核虚拟 HID / 消息注入」；`TryInjectMouseHid` / `TryInjectKeyHid` 失败即回退；`Backend` / `HidActive` 暴露给诊断 |

两个细节值得记：

- **粘滞模式（`_hidRelative`）**：相对模式下光标被游戏锁在窗口中心，按键必须由同一台设备发。若按下走绝对设备，会把光标拽到别处，点击落到游戏窗口外。第一次相对移动后整个会话锁定在相对设备上，直到会话结束。
- **`Down` 的顺序**：先发定位报文、再发按键报文（复用作者此前"同一条 INPUT 里 MOVE+DOWN 会命中旧坐标"的结论）。

`LANREMOTE_NO_VHID=1` 可强制走老路径，方便 A/B 对比。

---

## 七、性能预算

| 指标 | 数值 | 证据等级 |
|---|---|---|
| 控制端采样率 | 4 ms 一拍 ≈ 250 Hz | 代码确认（`FlushPendingMove`） |
| 每条相对鼠标报文 | 8 B（含 ID）+ IOCTL 头 ≈ 数十字节 | 代码确认 |
| 250 Hz 下带宽 | ≈ 2 KB/s 量级 | 估算 |
| 单次 `WriteFile` + 驱动处理开销 | 微秒级（`METHOD_BUFFERED` + 队列 + `VhfReadReportSubmit`） | **未实测**，需装驱动后跑探针计时 |
| 队列深度 | 64 槽 | 代码确认 |
| 键盘同时按键 | 6 键（HID 标准上限） | 代码确认 |
| 驱动 → HID 栈延迟 | 与真设备同级（同为 HID 类驱动提交） | 推断 |

结论：**瓶颈不在 VHF 这条链上**，250 Hz 的报文量对内核队列是很轻的负载。真正决定手感的还是编码延迟和网络 RTT。

---

## 八、安装与验证（5 步）

前提：被控端**关闭 Secure Boot**（BIOS/UEFI，不是系统设置），并且允许重启一次。

1. 驱动包已在 `tools\VirtualHid\pkg\`（`LanRemoteVhid.sys` / `.cat` / `.inf` / `LanRemoteTest.cer`）。
2. 管理员 PowerShell 跑 `tools\VirtualHid\install.ps1`：导入证书 → `bcdedit /set testsigning on` → `devgen` 建 `Root\LanRemoteVhid` → `pnputil /add-driver ... /install` → 尝试启动设备。
3. 第一次跑完必然没生效（testsigning 要重启才生效），**重启一次，再跑一遍 install.ps1**。
4. 验证设备：`Get-PnpDevice | ? InstanceId -like '*LANREMOTEVHID*'` 状态应为 `OK`；`Get-Service LanRemoteVhid` 应为 `Running`。
5. 验证链路：`dotnet run --project tools\InjectProbe -c Release`，看汇总表里「虚拟HID驱动」一行——钩子、Raw Input、窗口消息都应该有计数（对比第二节表里 `mouse_event` 的 Raw Input = 0）。
   然后开《鸣潮》实测：视角能转、开火能中，即通。

卸载：`tools\VirtualHid\uninstall.ps1`（删设备节点 + `pnputil /delete-driver`），再 `bcdedit /set testsigning off` + 重启。

---

## 九、已知边界（写清楚比藏起来好）

| 情况 | 现状 | 原因 |
|---|---|---|
| 被控端开了 ACE/EAC 的反作弊游戏 | **可能直接拒跑** | 测试签名驱动 = 系统处于测试模式，部分反作弊会拒绝在测试模式机器上启动。**注意区分：ACE 不排斥"虚拟 HID"这种设备**（同架构的 GameViewer `uuycinput` 在被控端正常运行、远控玩《鸣潮》正常），它排斥的是"驱动签名不正规/系统处于测试模式"这类环境异常。所以这是签名方式的代价，不是 VHF 路线的代价；产品化必须走 EV 证书 + 微软 attestation 签名 |
| 桌面上的相对鼠标手感 | 会吃到 Windows 指针加速 | HID 相对移动由系统自己加速（游戏读 Raw Input 不受影响，桌面会变"飘"）。老路径用 `SetCursorPos` 是 1:1，所以两种后端手感不同 |
| 副屏桌面点击 | 仍走消息注入 | 绝对 HID 只覆盖主显示器；`_monitorX/_monitorY != 0` 时回退老路径 |
| 多媒体键（音量/播放） | 走老路径 | `HidKeyMap` 只覆盖 104 键 |
| 同时按第 7 个键 | 丢失 | HID 键盘 6 键上限（GameViewer 也是） |
| 安全桌面（UAC / 登录界面） | 老问题，未变 | OS 设计性拦截，与本次改动无关 |

---

## 十、和 GameViewer 还差什么

按重要性排：

1. **绝对鼠标的多屏支持**（现在只覆盖主屏，副屏还是消息注入）。
2. **客户端可执行文件验签白名单**（现在只有 SDDL 限制管理员；发布版应加 ECDSA 验签，防止任意进程往虚拟键鼠里灌事件）。
3. **多句柄状态合并**（如果以后要做"多人同时控制同一台被控机"才需要）。
4. **虚拟屏 + 息屏**：GameViewer 用 UMDF IDD 建虚拟显示器、用 CCD 软拔物理屏 + `SetThreadExecutionState` 息屏；LanRemote 目前走的是"缩放被控端真实桌面"，这条线还没动。

---

## 附：本轮改动清单

- `tools\VirtualHid\Public.h`、`VirtualHid.c`、`LanRemoteVhid.inf` 重写（三集合 + 门控 + 队列 + 自旋锁 + SDDL）。
- `tools\VirtualHid\build-driver.ps1`、`pack-and-sign.ps1`、`install.ps1` 改造（`$PSScriptRoot`、`/utf-8`、证书兜底、5 步安装）。
- 产物：`out\LanRemoteVhid.sys`（19,736 B），`pkg\` 已 inf2cat + signtool 签名。
- 新增 `src\LanRemote.Agent\Input\Hid\VirtualHidDevice.cs`、`HidKeyMap.cs`。
- 改 `src\LanRemote.Agent\Input\InputInjector.cs`：HID 分支 + 回退 + VHID 版点击诊断 + `IDisposable`（释放设备句柄）。
- 改 `src\LanRemote.Agent\AgentSession.cs`：`RebuildPipeline` 拆除时 `_injector?.Dispose()`。
- 改 `tools\InjectProbe\Program.cs`：按 v2 报文布局（键盘 8B / 相对 7B / 绝对 7B）上报，新增绝对鼠标步骤。