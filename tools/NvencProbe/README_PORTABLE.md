# NvencProbe — 进程内 NVENC 零拷贝编码可行性探针（可移植清单 + 验收报告）

## 1. 工程性质

- 独立 C# 控制台工程，**不引用 `src\` 下任何项目**，无 `ProjectReference`、无第三方 NuGet 包。
- 目标框架 `net8.0-windows`，平台 `x64`，`AllowUnsafeBlocks` 开启。
- **framework-dependent** 构建（非 self-contained、非单文件）；目标机已装 .NET Runtime 8.0。
- 形态：D3D11 纹理直接喂 `nvEncodeAPI64.dll`，同步模式下每帧 `MapInputResource → EncodePicture → LockBitstream` 取回 Annex-B HEVC；验证可去掉 ffmpeg 子进程/管道边界。

## 2. 需要拷贝的完整文件清单

从 `tools\NvencProbe\` 整目录拷贝，相对路径如下（共 1 个 csproj + 9 个 .cs）：

```
NvencProbe.csproj
Program.cs
D3D\D3D11.cs
Nvenc\Api.cs
Nvenc\Encoder.cs
Nvenc\Enums.cs
Nvenc\Structs.cs
Sources\IFrameSource.cs
Sources\SyntheticSource.cs
Sources\DxgiSource.cs
```

`bin\`、`obj\` 为构建产物，**不必拷贝**，目标机本地 build 即可重新生成。

### 2.1 原生 / 系统依赖（随目标机自带，不打包）

| 依赖 | 来源 | 说明 |
| --- | --- | --- |
| `nvEncodeAPI64.dll` | `C:\Windows\System32\`（NVIDIA 驱动） | NVENC 编码器，探针 P/Invoke 加载 |
| `d3d11.dll` / `dxgi.dll` / `kernel32.dll` | Windows 系统 | D3D11 设备、桌面复制、内存/线程 |
| .NET Runtime 8.0 | 目标机已装 8.0.4 / 8.0.6 | framework-dependent 运行所需 |

无 `PackageReference`、无额外 native 库、无资源文件。

## 3. 构建与运行命令（Windows PowerShell 5.1，无 `&&` / `||`）

> 目标机 PowerShell 5.1 不认 `&&`、`||`；下列命令均可在 5.1 直接逐条粘贴执行。

### 3.1 构建（在 NvencProbe 目录下）

```powershell
dotnet build NvencProbe.csproj -c Release -p:Platform=x64
```

产物：`.\bin\Release\net8.0-windows\NvencProbe.exe`（framework-dependent，约 143 KB）。

### 3.2 直接运行 exe

```powershell
.\bin\Release\net8.0-windows\NvencProbe.exe --source synthetic --chroma 420 --duration 60 --out probe420.hevc
```

### 3.3 或用 dotnet run

```powershell
dotnet run --project NvencProbe.csproj -c Release -- --chroma 444 --duration 60
```

## 4. 命令行参数

| 参数 | 取值 | 默认 | 说明 |
| --- | --- | --- | --- |
| `--source` | `synthetic` / `dxgi` | `synthetic` | 合成渐变帧 / 真实桌面桌面复制 |
| `--chroma` | `420` / `444` | `420` | 420=NV12；444=打包 AYUV（Rext）。**444 的全部实测来自 synthetic AYUV 源；真实桌面 444 未实现**（见 §5.1 与 §7 缺口说明） |
| `--width` / `--height` | 整数 | `2560` / `1600` | synthetic 分辨率；dxgi 以桌面实际尺寸为准 |
| `--fps` | 整数 | `30` | 目标帧率（RcParams 时间基准） |
| `--seconds` / `--duration` | 秒 | `5` | 长跑时长；按墙钟运行，每秒打印一行 `[METRIC]` |
| `--out` | 路径 | `probe.hevc` | 输出 Annex-B HEVC |
| `--thread-priority` | `normal` / `high` | `normal` | 编码线程优先级；`high`=High（**非 Realtime**） |
| `--multipass` | `disabled` / `qres` | `disabled` | `qres`=NV_ENC_TWO_PASS_QUARTER_RESOLUTION |

> 缺口提示：`--chroma 444` 与 `--source dxgi` 目前**不能组合**——真实桌面 444 需要在 GPU 侧把 BGRA 转成 AYUV（VideoProcessorBlt 或 compute shader）后再喂 NVENC，该转换段尚未实现。**420 零拷贝可直接落地；真彩 4:4:4 零拷贝还需补一段 GPU 色彩转换。**

## 5. 本地实测结果（RTX 5070 / 驱动 617.14 / nvEncodeAPI 32.0.16.1714 / API 13.1）

> 以下为开发机本地可行性参考；**最终 3060（MENGYAN）验收由用户统一执行**，本机不作为被控端自测结论。

### 5.1 420 vs 444 同参对比（synthetic AYUV 源，2560×1600@30，cq24，VBR，P1，ULL，6s，normal，multipass disabled）

> 下表 444 列全部来自 synthetic AYUV 源；**真实桌面（dxgi）444 未实现**，不存在桌面 4:4:4 零拷贝实测。

| 指标 | 420 (NV12 / Main) | 444 (AYUV / Rext) |
| --- | --- | --- |
| 平均 fps | 80.88 | 72.80 |
| 最低秒级 fps | 82.16 | 72.19 |
| 平均每帧编码 | 3.323 ms | 5.290 ms |
| 平均码率 | 5.07 Mbps | 4.03 Mbps |
| 进程平均 CPU（16 逻辑核） | 4.81% | 4.05% |
| 低于达标线(95%)秒数 | 0 | 0 |
| 掉零(fps=0)秒数 | 0 | 0 |
| 码流校验 | HEVC Main / yuv420p / 无 B 帧 | HEVC Rext / yuv444p / 无 B 帧 |

### 5.2 multipass qres 开关对比（420，2560×1600，4s，normal）

| multipass | 平均 fps | 每帧编码 | 平均码率 | 进程 CPU |
| --- | --- | --- | --- | --- |
| disabled | 75.07 | 4.102 ms | 3.61 Mbps | 4.40% |
| qres (TwoPassQuarter) | 65.86 | 5.394 ms | 2.94 Mbps | 3.97% |

方向：开 qres 后码率约降 19%，每帧编码慢约 1.3 ms（首遍 1/4 分辨率带来额外开销）。

### 5.3 线程优先级对比（420，2560×1600，4s，multipass disabled）

| 线程优先级 | 平均 fps | 每帧编码 | 平均码率 | 进程 CPU |
| --- | --- | --- | --- | --- |
| normal | 75.07 | 4.102 ms | 3.61 Mbps | 4.40% |
| high (High，非 Realtime) | 78.02 | 4.143 ms | 3.76 Mbps | 4.35% |

空闲机上两者接近；`high` 显式把编码线程置为 High，规避 **HAGS 开启 + 显存近满时 Realtime + 显存满导致驱动冻结编码器** 的风险（用户机显存约 90%）。

### 5.4 dxgi 真实桌面（3440×1440，B8G8R8A8 → NVENC ARGB 打包 → 420 HEVC）

| 指标 | 数值 |
| --- | --- |
| 平均 fps | 91.09 |
| 每帧编码 | 6.714 ms |
| 平均码率 | 77.00 Mbps（真实屏幕内容，见 §8 备注） |
| 进程 CPU | 1.17% |
| 码流校验 | HEVC Main / yuv420p / 无 B 帧 |

### 5.5 GPU 引擎利用率（外侧 nvidia-smi 对齐采样）

编码期间采样（250ms 间隔）：`utilization.encoder` 10–13%，`utilization.decoder` 0%，`utilization.gpu` 91–97%，显存占用约 10.4 GB；空闲时 encoder=0%。

对齐方式：探针每条 `[METRIC]` 都带 `ts=<UTC epoch ms>`，外侧用 `nvidia-smi` 按同一时间戳对齐：

```powershell
nvidia-smi --query-gpu=utilization.encoder,utilization.decoder,utilization.gpu,memory.used --format=csv -lms 250
```

## 6. 零拷贝交叉证据（4:2:0 是否真无 CPU 回读）

探针未把 GPU 像素回读到 CPU 做编码输入；编码器输入为 D3D11 纹理句柄（零拷贝）。三条交叉证据：

1. **进程 CPU 时间增量**：420 长跑平均 CPU 4.81%（16 逻辑核），dxgi 仅 1.17%。若发生整帧像素 CPU 回读，CPU% 会随分辨率/帧率显著抬升；当前低位与 GPU 侧编码一致。
2. **每帧编码耗时**：420 平均 3.32 ms、444 5.29 ms、dxgi 6.71 ms（**为个位数毫秒，未达亚毫秒级**，如实记录）。测量口径为 `MapInputResource + EncodePicture + LockBitstream` 整段；输出码流从 NVENC bitstream buffer 拷贝写出，属码流写回，不是像素回读。
3. **GPU 引擎利用率**：编码期间 encoder 10–13%、decoder 0%（见 §5.5），空闲归零；证明编码负载落在 GPU NVENC 单元，而非 CPU 软编。

> 说明：synthetic 源在暂存纹理上填充渐变/色块后 `CopyResource` 到 GPU 默认纹理，该填充是**源画面生成**，不构成对编码输出的 CPU 回读。

## 7. P-B 三项（NVENC 保活）结论

### ① 最高性能优先 / 电源-延迟模式

- 已逐字段核对本地 `nvEncodeAPI.h`（API 13.1）：**未暴露独立的电源 / P-State / 时钟性能字段**。
- 对照 Sunshine `nvenc_latency_over_power`：其语义是"请求高功耗模式以绕过 NVIDIA 自适应 P-State"，该治理在 **NVML / 驱动 / OS 层**，不在 `nvEncodeAPI` 范围内。
- 结论：本 SDK 内该旋钮**不可用**（按纪律如实报告，不臆造字段名）。NVENC 侧低延迟/高性能已由 `tuningInfo=ULTRA_LOW_LATENCY` + `preset P1` + `zeroReorderDelay` 表达；GPU 功耗/时钟治理未接入探针，如需在 3060 上压 P-State，需另走 NVML/驱动层。

### ② 线程优先级 `--thread-priority high`

- 已实现：编码线程显式置为 High（`ThreadPriority.Highest`），**不是 Realtime**。
- 对比数据见 §5.3。理由：HAGS 开启且显存接近满时，Realtime + 显存满可能冻结编码器；High 为安全档。

### ③ multipass = QUARTER_RESOLUTION

- 已实现：`--multipass qres` → `NV_ENC_RC_PARAMS::multiPass = NV_ENC_TWO_PASS_QUARTER_RESOLUTION`（枚举值 1，对标 ffmpeg `-multipass qres`）。
- 开/关码率与耗时对比见 §5.2。单帧 VBV/HRD 上限只能走 SDK，ffmpeg 命令行无法硬凑。

## 8. 已知限制 / 备注

- **Flush（EOS drain）**：本探针同步、无 B 帧配置下，EOS 后锁缓冲会永久阻塞；探针 `Flush` 为空操作直接返回——每帧已即时 Lock/Unlock 取回输出，无内部队列残留，编码器资源在 `Dispose` 销毁。
- **dxgi 输入格式**：桌面复制纹理为 `B8G8R8A8_UNORM`，内存序 B/G/R/A 与 NVENC `ARGB(0x01000000)` 一致；注册为打包 ARGB，编码器内部转 420。
- **444 dxgi 未实现**：444 实测走 synthetic AYUV 源；真实桌面 444 需在 GPU 侧把 BGRA 转成 AYUV（VideoProcessorBlt 或 compute shader）后再喂 NVENC，该 GPU 色彩转换段尚未补。**420 零拷贝可直接落地；真彩 4:4:4 零拷贝还需补这段 GPU 色彩转换。**
- **dxgi 码率偏高**：真实屏幕内容在 cq24 下观测到约 77 Mbps（3440×1440），需在 3060 目标机复核是否为屏幕细节/噪声导致。
- **环境**：本机 RTX 5070 / 驱动 617.14；3060 Laptop（MENGYAN，驱动 610.74）最终验收由用户执行，本报告数据不跨机套用。
