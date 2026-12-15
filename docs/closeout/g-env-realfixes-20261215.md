# 探测层三条真机缺陷修复（2026-12-15）

范围：只修用户点名的三条真机缺陷，不碰 D3 / C 组 / B3 / B4 / 50 档；只本地提交，未推 gitee、未打包、未部署。
基线提交：`a65d231`（三层环境自适应接进主链路）。

---

## 一、缺陷 1：`QueryVideoMemoryInfo.CurrentUsage` 恒读 0，显存水位保护是死代码

### 定位结论（与最初的两种猜测都不同）

用 `_probe\vramdiag`（真机一次性诊断器）验证了三件事：

| 猜测 | 结论 | 证据 |
|---|---|---|
| 返回值没检查 | **不成立** | 四块适配器 `QueryVideoMemoryInfo` 全部 `HRESULT=0x00000000 S_OK` |
| 结构体偏移/版本不对（DXGI 1.4） | **不成立** | 0xCD 填充后驱动完整写回 32 字节；`Budget=11175MB`、`AvailableForReservation=5716MB` 合理；字段顺序 Budget→CurrentUsage→AvailableForReservation→ReservedForReservation 与头文件一致；槽位 14 正确 |
| **语义** | **成立** | `CurrentUsage` 是 **per-process** 用量，不是机器级占用 |

决定性实验：同一时刻 `nvidia-smi` 显示整机已用 9074/12227 MiB，而 DXGI `CurrentUsage=0.00MB`；本进程创建 32 张 2048×2048 RGBA8（≈512MB）纹理后，同一适配器 `CurrentUsage` 才跳到 7.36MB（WDDM 惰性提交，实际只提交 7MB）。

旁证：三块冒名 5070 的 `Budget/CurrentUsage` 完全一致 —— 同一块物理卡在背后（见缺陷 2）。

### 修法

机器级占用改由 **LUID 键控**的两级来源取，DXGI 只保留 per-process 语义并改名：

1. `VideoMemoryInfo` 拆字段：`ProcessUsageBytes`（原 `CurrentUsage`，per-process）、`MachineUsedBytes`/`MachineTotalBytes`/`MachineUsageSource`/`MachineUsageReadable`/`MachineUsageRatio`。
2. 一级来源 **NVML 单卡**：仅当"整机恰好 1 块 NVIDIA GPU 且主屏归属就是 NVIDIA 卡"时用 device#0（口径与 nvidia-smi 同源，无错卡风险）。冷启动只多几毫秒。
3. 二级来源 **PDH** `\GPU Adapter Memory(*)\Dedicated Usage`：实例名本身是 `luid_0x{High}_0x{Low}_phys_0`，按 LUID 精确。首次要拉起 GPU 性能计数器提供程序，本机实测冷启动 **~1.6s**，故只在上一级给不出确定值时兜底。
4. `Windows 的 nvml.dll 不导出 nvmlDeviceGetLuid`（本机 `GetProcAddress=0x0`，实测），所以多卡时**不给总量、不猜是哪块卡**，如实标不可读。
5. 决策层 `VramRatio` 改为 `double?`：机器级不可读时**跳过水位判断**并写明原因，不许当 0（当 0 等于保护又失效），也不许猜。

### 本机前后对比（同一台机）

| 项 | 修复前 | 修复后 |
|---|---|---|
| 显存占用 | `0/11175MB`（per-process，恒 0） | `10042/12227MB`（机器级，`NVML 机器级(单卡,legacy)`），占用比 `0.821` |
| `vram>0.85 → high` | 永远不触发（死代码） | 真机 0.821 → realtime（正确）；夹具 0.875 → high（单测 ⑯） |

---

## 二、缺陷 2：IddCx 虚拟屏冒用 5070 的 Description/显存，1 块物理卡被枚举成 3 块

### 真机形态（LAN，2026-12-15）

- WMI / PnP：只有 1 块 `NVIDIA GeForce RTX 5070` + `MuMu Virtual Display Adapter` + `GameViewer Virtual Display Adapter`。
- DXGI：3 块同名 5070（显存全 `11943MB`）+ 1 块 `Microsoft Basic Render Driver`。
- 旧代码 `VirtualScreenMatcher.IsVirtual("", desc.Description)` 按名字判 → 三块全判物理。

### 修法：只认 LUID ↔ 设备路径取证

新增 `Encoding/DisplayAdapterIdentity.cs`：

- `DisplayConfigGetDeviceInfo(DISPLAYCONFIG_DEVICE_INFO_GET_ADAPTER_NAME=4)`，入参只需 DXGI 的 `AdapterLuid`，返回 `adapterDevicePath`：`\\?\PCI#VEN_10DE&…` = 物理，`\\?\ROOT#DISPLAY#…` = 根枚举（IddCx 虚拟屏 / 基础渲染）。
- 不依赖"该适配器上有没有接显示器"，比 QDC source-name 更稳。
- 分类优先级：DXGI `SOFTWARE` 标记 → 身份类别（`ROOT`/`SWD` → Virtual，`PCI` → 按 VEN 分核显/独显）→ 无取证时按厂商落物理但 `IdentitySource` 如实写"不可读"。
- **Description 与 DedicatedVideoMemory 从此只进日志，不做判据。**

### 本机前后对比

| 项 | 修复前 | 修复后 |
|---|---|---|
| 适配器计数 | 物理 3 / 虚拟 0 / 软件 1 | **物理 1** / 虚拟 2 / 软件 1 |
| 采集路径 | 3 块物理 + 主屏 #0 独显 → `DdaGrabLuidLocked` | 单物理 → `SameCardDirect` |
| 取证 | 无（只有描述字符串） | `#0 PCI#VEN_10DE&DEV_2F04…#…` / `#1 ROOT#DISPLAY#0001` / `#2 ROOT#DISPLAY#0000` |
| 旁证 | — | PDH 实例表里只有 `luid_..._0x17a7c`（5070）与 `luid_..._0x18df4`（WARP），两块冒名屏**没有任何实例** |

---

## 三、缺陷 3：首次探测 391ms 仍在建流那一刻执行

### 修法

- `EnvAdaptation.StartPrefetch()`：Agent 进程启动时（`AgentEntry.RunAgent` 里 `Log.Init` 之后）拉一个 `BelowNormal` 后台线程预取一次决策，与控制端是否连入无关。
- `EnvAdaptation.TryGetDecision()`：建流路径**只读缓存**；没预热好立刻返回 `PrefetchPending=true` 的"未就绪"兜底决策（0 等待、不重探、不抛）。**此处禁止调用 `EnsureDecision()`**，否则缺陷原样复发。
- `H264Encoder` 构造与 `StartProcessLocked` 改用 `TryGetDecision()`（原来是构造期 `EnsureDecision()` 同步探测）。
- `EnsureDecision()` 保留给预取线程 / 诊断 / 单测。

### 本机前后对比

| 项 | 修复前 | 修复后 |
|---|---|---|
| 建流路径上的探测耗时 | 391ms（同步，按下连接那刻） | **0ms**（`TryGetDecision` 实测 0ms） |
| 探测发生时机 | 建流瞬间 | 进程启动后台预取（本机冷启动 261~421ms，异步） |
| 缓存未就绪 | 不存在这种状态 | 零等待兜底，链路行为与接入前一致 |

---

## 四、闸门

| 项 | 结果 |
|---|---|
| `dotnet build LanRemote.sln -c Release` | **0 警告 / 0 错误** |
| UnitTests | **461 PASS / 0 FAIL / EXIT=0**（上轮 434 → +27：⑯显存 3 + ⑰不可读 3 + ⑱分类 6 + ⑱b去重 4 + ⑲预取 11） |
| 本机只读探测前后对比 | 见上三张表 |
| 开关全关（`LANREMOTE_ENV_PROBE/PLAN/FALLBACK=0`） | 探测 `ran=False 用时=0ms`、无计划、`applied=False`；候选顺序 `h264_nvenc → h264_qsv → h264_amf → libx264`（HEVC 同理）**逐字与改动前一致** |
| MENGYAN 真机取证 | **阻塞**，见下 |

### MENGYAN 真机取证阻塞（未伪造任何读数）

`192.168.31.8`：ICMP 不通；端口 `445=False`、`8765=True`、`135=True`、`23108=False`、`5985=False`、`3389=False`。
即：**没有任何可投放并执行文件的通道**（SMB/WinRM/RDP 全关），唯一开放的 8765 是本轮明令禁止建会话的远控端口，且机器上跑的是旧构建（不含本轮机器级显存读数）。
要在遵守"不建会话 / 不换 exe / 不重启服务 / 不发布包"的前提下拿到 3060 上的三个数字，需要其中一条：

1. 开放 445 或 5985（或临时允许一次 `CloseoutCheck ready` 之外的只读文件投放）；
2. 或由人在 MENGYAN 上手动执行一次只读诊断：把 `_probe\envsmoke\bin\Release\net8.0-windows\` 整个目录拷到任意目录（如 `E:\Agent\diag\envsmoke\`），运行 `EnvSmoke.exe`，把输出贴回来，跑完删目录；
3. 或用 `E:\Agent\LanRemote.Agent.exe --probe-display`（旧构建，只能给分辨率链路，给不了本轮三个数字）。

---

## 五、撤回/回退

三条改动互相独立：
- 显存：`ProbeMachineVram` 读不到 → `MachineUsageReadable=false` → 决策跳过水位（与"保护不生效"等价，不会误降级）。
- 虚拟屏：取证查询失败 → `IdentitySource="不可读"` → 按厂商落物理（等价旧行为），日志写明"没证据"。
- 预取：`StartPrefetch()` 不调用即回到"建流时取决策"，且 `TryGetDecision` 未就绪兜底与旧链路等价。
