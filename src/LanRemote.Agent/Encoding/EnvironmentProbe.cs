using System.Runtime.InteropServices;
using LanRemote.Agent.Capture;
using LanRemote.Shared.Video;
using Microsoft.Win32;

namespace LanRemote.Agent.Encoding;

/// <summary>
/// 环境探测器接口。会话建立时全量探测一次；运行中由 <see cref="LightRefresh"/> 做轻量刷新。
/// 测试/替身实现这个接口喂伪造环境，不碰真硬件。
/// </summary>
public interface IEnvironmentProbe
{
    /// <summary>全量探测。任何异常/超时/空结果都必须退到保守环境，不许把异常外泄。</summary>
    EncodeEnvironment Probe();

    /// <summary>轻量刷新：只刷变化项（显存/功耗/会话态），不做重活；失败沿用旧快照。</summary>
    EncodeEnvironment LightRefresh(EncodeEnvironment current);
}

/// <summary>
/// 基于 DXGI / NVML / 注册表的真实探测器。
///
/// 兜底铁律：探测抛异常、超时、DXGI 枚举为空、NVML 缺失、无任何硬件编码后端，
/// 这五种情况都不得向外抛异常；统一退到 <see cref="EncodeEnvironment.Conservative"/>，
/// 由决策层产出 gdigrab + 软编，会话照常建立，只记一条降级原因。
///
/// 已验证的 COM 槽位（沿用 tools/NvencProbe）：IDXGIAdapter EnumOutputs=7、GetDesc=8；
/// IDXGIOutput GetDesc=7；IDXGIOutput1 DuplicateOutput=22；AcquireNextFrame=8；ReleaseFrame=14。
/// </summary>
public sealed class DxgiEnvironmentProbe : IEnvironmentProbe
{
    private const uint DxgiAdapterFlagSoftware = 0x2;
    private const uint SmRemoteSession = 0x1000;

    // COM 的 IID 必须是规范里逐字的值：写错一个字符，QueryInterface 静默失败，
    // 探测就会永远落在"SOFTWARE 标记读不到 / 显存读不到"的假象里（2026-12-15 真机冒烟踩到）。
    private static readonly Guid IidDxgiFactory1 = new("770AAE78-F26F-4DBA-A829-253C83D1B387");
    private static readonly Guid IidDxgiAdapter1 = new("29038F61-3839-4626-91FD-086879011A05");
    private static readonly Guid IidDxgiAdapter3 = new("645967A4-1392-4310-A798-8053CE3E93FD");
    private static readonly Guid IidDxgiOutput1 = new("00cddea8-939b-4b83-a340-a685226666cc");
    private static readonly Guid IidTexture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    // 适配器身份取证（LUID → 设备接口路径），判物理/虚拟的唯一证据来源。
    private readonly DisplayAdapterIdentityProbe _identityProbe = new();

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DxgiAdapterDesc
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public UIntPtr DedicatedVideoMemory;
        public UIntPtr DedicatedSystemMemory;
        public UIntPtr SharedSystemMemory;
        public long AdapterLuid;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DxgiAdapterDesc1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public UIntPtr DedicatedVideoMemory;
        public UIntPtr DedicatedSystemMemory;
        public UIntPtr SharedSystemMemory;
        public long AdapterLuid;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DxgiQueryVideoMemoryInfo
    {
        public ulong Budget;
        public ulong CurrentUsage;
        public ulong AvailableForReservation;
        public ulong ReservedForReservation;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DxgiRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DxgiOutputDesc
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        public DxgiRect DesktopCoordinates;
        public int AttachedToDesktop;
        public uint Rotation;
        public IntPtr Monitor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11Texture2DDesc
    {
        public uint Width;
        public uint Height;
        public uint MipLevels;
        public uint ArraySize;
        public uint Format;
        public uint SampleCount;
        public uint SampleQuality;
        public uint Usage;
        public uint BindFlags;
        public uint CpuAccessFlags;
        public uint MiscFlags;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumAdaptersDelegate(IntPtr factory, uint index, out IntPtr adapter);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumOutputsDelegate(IntPtr adapter, uint index, out IntPtr output);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetAdapterDescDelegate(IntPtr adapter, IntPtr desc);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int QueryVideoMemoryDelegate(IntPtr adapter3, uint node, uint group, IntPtr info);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetOutputDescDelegate(IntPtr output, IntPtr desc);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int QueryInterfaceDelegate(IntPtr comObj, in Guid riid, out IntPtr ppv);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DuplicateOutputDelegate(IntPtr output1, IntPtr device, out IntPtr duplication);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int AcquireNextFrameDelegate(IntPtr dup, uint timeoutMs, IntPtr frameInfo, out IntPtr resource);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ReleaseFrameDelegate(IntPtr dup);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetTexture2DDescDelegate(IntPtr texture, IntPtr desc);

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory(in Guid riid, out IntPtr factory);

    // 原来用 CreateDXGIFactory + IID_IDXGIFactory1（770AAE78…）会直接 E_NOINTERFACE（0x80004002）：
    // CreateDXGIFactory 只认 IID_IDXGIFactory（7B7166EC…），要 IDXGIFactory1 必须走 CreateDXGIFactory1。
    // 2026-12-15 真机冒烟实测踩到：整条探测永远落在"探测异常"兜底，矩阵单测用替身所以看不出来。
    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(in Guid riid, out IntPtr factory);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibrary(string name);
    [DllImport("kernel32.dll")]
    private static extern bool FreeLibrary(IntPtr handle);
    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    // PDH：机器级显存占用的 LUID 键控来源（实例名就是 luid_0x…_0x…）。
    private const uint PdhFmtLarge = 0x00000400;
    private const uint PdhMoreData = 0x800007D2;

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhCounterValueItem
    {
        public IntPtr Name;   // LPWSTR
        public uint CStatus;
        public long Value;    // PDH_FMT_COUNTERVALUE（Large 口径）
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQueryW(string? dataSource, UIntPtr userData, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(IntPtr query, string path, UIntPtr userData, out IntPtr counter);
    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint bufferSize, out uint itemCount, IntPtr buffer);
    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr query);
    [DllImport("d3d11.dll", CharSet = CharSet.Unicode)]
    private static extern int D3D11CreateDevice(IntPtr pAdapter, uint driverType, IntPtr software, uint flags,
        IntPtr featureLevels, uint featureLevelCount, uint sdkVersion,
        out IntPtr device, out uint featureLevelOut, out IntPtr context);

    /// <inheritdoc />
    public EncodeEnvironment Probe()
    {
        try
        {
            var env = ProbeCore();
            if (env.Adapters.Count == 0)
            {
                return EncodeEnvironment.Conservative("DXGI 枚举为空：未发现任何适配器，退回 gdigrab + 软编");
            }

            // 无任何硬件编码后端也是兜底场景：保留探测结果，但标记走保守编码。
            if (!env.EncoderBackends.Any(b => b != EncoderKind.Software))
            {
                env.DegradeReason = "无可用硬件编码后端（NVENC/QSV/AMF/MF 均不可加载），退回软编";
            }

            return env;
        }
        catch (Exception ex)
        {
            return EncodeEnvironment.Conservative($"探测异常：{ex.Message}，退回 gdigrab + 软编");
        }
    }

    /// <inheritdoc />
    public EncodeEnvironment LightRefresh(EncodeEnvironment current)
    {
        if (current == null!) return EncodeEnvironment.Conservative("刷新为空快照");
        try
        {
            var refreshed = ProbeCore();
            // 轻量刷新只接管易变项；适配器拓扑与主屏归属沿用新探测，失败则整条沿用旧快照。
            if (refreshed.Adapters.Count == 0) return current;
            refreshed.ProbeFailed = current.ProbeFailed;
            refreshed.DegradeReason = current.DegradeReason;
            return refreshed;
        }
        catch
        {
            return current;
        }
    }

    private EncodeEnvironment ProbeCore()
    {
        int hr = CreateDXGIFactory1(in IidDxgiFactory1, out IntPtr factory);
        if (hr != 0) throw new InvalidOperationException($"CreateDXGIFactory1 失败 HRESULT=0x{hr:X8}");

        var adapters = new List<AdapterInfo>();
        var outputs = new List<(int AdapterIndex, IntPtr Output, string DeviceName)>();
        try
        {
            IntPtr factoryVtbl = Marshal.ReadIntPtr(factory);
            var enumAdapters = Marshal.GetDelegateForFunctionPointer<EnumAdaptersDelegate>(
                Marshal.ReadIntPtr(factoryVtbl, 7 * IntPtr.Size));

            for (uint i = 0; ; i++)
            {
                if (enumAdapters(factory, i, out IntPtr adapter) != 0) break;

                try
                {
                    var info = ReadAdapter(adapter);
                    if (info != null)
                    {
                        int adapterIndex = adapters.Count;
                        adapters.Add(info);
                        foreach (var (output, deviceName) in EnumerateOutputs(adapter))
                        {
                            outputs.Add((adapterIndex, output, deviceName));
                        }
                    }
                }
                finally
                {
                    Marshal.Release(adapter);
                }
            }
        }
        finally
        {
            Marshal.Release(factory);
        }

        int? ownerIndex = ResolveOwnerIndex(adapters, outputs);
        var backends = ProbeBackends();
        var power = ProbePower();
        bool hags = TryReadHags();
        SessionInfo session;
        try
        {
            session = ProbeSession(ownerIndex, adapters, outputs);
        }
        finally
        {
            // 探测期内用完即释放 Output 句柄，避免 5 秒轻量刷新反复泄漏。
            foreach (var (_, output, _) in outputs)
            {
                if (output != IntPtr.Zero) Marshal.Release(output);
            }
        }

        return new EncodeEnvironment
        {
            Adapters = adapters,
            DisplayOwnerAdapterIndex = ownerIndex,
            EncoderBackends = backends,
            Vram = ProbeVram(adapters, ownerIndex),
            Power = power,
            Hags = hags,
            Session = session,
        };
    }

    private AdapterInfo? ReadAdapter(IntPtr adapter)
    {
        IntPtr vtbl = Marshal.ReadIntPtr(adapter);
        var getDesc = Marshal.GetDelegateForFunctionPointer<GetAdapterDescDelegate>(
            Marshal.ReadIntPtr(vtbl, 8 * IntPtr.Size));

        int size = Marshal.SizeOf<DxgiAdapterDesc>();
        IntPtr block = Marshal.AllocHGlobal(size);
        try
        {
            for (int z = 0; z < size; z++) Marshal.WriteByte(block, z, 0);
            int descHr = getDesc(adapter, block);
            if (descHr != 0) return null;
            var desc = Marshal.PtrToStructure<DxgiAdapterDesc>(block);

            uint flags = ReadAdapterFlags(adapter);
            bool isSoftware = (flags & DxgiAdapterFlagSoftware) != 0;
            ulong luid = PackLuid(desc.AdapterLuid);

            // 物理/虚拟取证：只认 LUID ↔ 设备接口路径（GET_ADAPTER_NAME）。
            // 以前是 `VirtualScreenMatcher.IsVirtual("", desc.Description)` —— 按名字判，
            // 而 MuMu / GameViewer 的 IddCx 虚拟屏直接冒用 5070 的 Description，
            // 于是 1 块物理卡被枚举成 3 块"物理 5070"。描述/显存从此只做日志，不做判据。
            var identity = _identityProbe.Query(luid);
            var (role, isVirtual, roleSoftware) = AdapterIdentityClassifier.Classify(identity, desc.VendorId, isSoftware);
            isSoftware |= roleSoftware;

            var vendor = VendorMap.FromVendorId(desc.VendorId);

            return new AdapterInfo
            {
                Luid = luid,
                Vendor = vendor,
                VendorId = desc.VendorId,
                DedicatedVideoMemoryBytes = desc.DedicatedVideoMemory.ToUInt64(),
                IsSoftwareAdapter = isSoftware,
                IsVirtualDisplay = isVirtual,
                Role = role,
                Description = desc.Description ?? string.Empty,
                DevicePath = identity.DevicePath,
                IdentitySource = identity.Source,
                Identity = identity.Kind,
            };
        }
        finally
        {
            Marshal.FreeHGlobal(block);
        }
    }

    private uint ReadAdapterFlags(IntPtr adapter)
    {
        int qhr = QueryInterface(adapter, in IidDxgiAdapter1, out IntPtr adapter1);
        if (qhr != 0) return 0;
        try
        {
            IntPtr vtbl = Marshal.ReadIntPtr(adapter1);
            var getDesc1 = Marshal.GetDelegateForFunctionPointer<GetAdapterDescDelegate>(
                Marshal.ReadIntPtr(vtbl, 10 * IntPtr.Size));
            int size = Marshal.SizeOf<DxgiAdapterDesc1>();
            IntPtr block = Marshal.AllocHGlobal(size);
            try
            {
                for (int z = 0; z < size; z++) Marshal.WriteByte(block, z, 0);
                getDesc1(adapter1, block);
                var desc1 = Marshal.PtrToStructure<DxgiAdapterDesc1>(block);
                return desc1.Flags;
            }
            finally
            {
                Marshal.FreeHGlobal(block);
            }
        }
        finally
        {
            Marshal.Release(adapter1);
        }
    }

    private List<(IntPtr Output, string DeviceName)> EnumerateOutputs(IntPtr adapter)
    {
        var result = new List<(IntPtr, string)>();
        IntPtr vtbl = Marshal.ReadIntPtr(adapter);
        var enumOutputs = Marshal.GetDelegateForFunctionPointer<EnumOutputsDelegate>(
            Marshal.ReadIntPtr(vtbl, 7 * IntPtr.Size));

        for (uint i = 0; ; i++)
        {
            int ehr = enumOutputs(adapter, i, out IntPtr output);
            if (ehr != 0) break;
            try
            {
                var desc = ReadOutputDesc(output);
                if (!string.IsNullOrEmpty(desc.DeviceName))
                {
                    result.Add((output, desc.DeviceName));
                }
                else
                {
                    Marshal.Release(output);
                }
            }
            catch
            {
                Marshal.Release(output);
            }
        }

        // 所有权在 ResolveOwnerIndex 里判定；这里把 IntPtr 交给上层按适配器归属释放。
        return result;
    }

    private static DxgiOutputDesc ReadOutputDesc(IntPtr output)
    {
        IntPtr vtbl = Marshal.ReadIntPtr(output);
        var getDesc = Marshal.GetDelegateForFunctionPointer<GetOutputDescDelegate>(
            Marshal.ReadIntPtr(vtbl, 7 * IntPtr.Size));
        int size = Marshal.SizeOf<DxgiOutputDesc>();
        IntPtr block = Marshal.AllocHGlobal(size);
        try
        {
            for (int z = 0; z < size; z++) Marshal.WriteByte(block, z, 0);
            getDesc(output, block);
            return Marshal.PtrToStructure<DxgiOutputDesc>(block);
        }
        finally
        {
            Marshal.FreeHGlobal(block);
        }
    }

    private static int? ResolveOwnerIndex(List<AdapterInfo> adapters, List<(int AdapterIndex, IntPtr Output, string DeviceName)> outputs)
    {
        string? primaryName = null;
        try
        {
            var monitors = Monitors.Enumerate();
            var primary = monitors.FirstOrDefault(m => m.Primary) ?? monitors.FirstOrDefault();
            primaryName = primary?.Name;
        }
        catch
        {
            primaryName = null;
        }

        if (string.IsNullOrEmpty(primaryName)) return null;

        // 输出归属按 adapter 索引 + DeviceName 匹配；不用 output 序号猜物理屏。
        foreach (var (adapterIndex, _, deviceName) in outputs)
        {
            if (string.Equals(deviceName, primaryName, StringComparison.OrdinalIgnoreCase))
            {
                return adapterIndex < adapters.Count ? adapterIndex : null;
            }
        }

        return null;
    }

    private static List<EncoderKind> ProbeBackends()
    {
        var backends = new List<EncoderKind>();

        // NVENC：nvEncodeAPI DLL 实际可加载才算存在，不按 NVIDIA 厂商名推断。
        if (BackendLoadable("nvEncodeAPI64.dll", "nvEncodeAPI.dll")) backends.Add(EncoderKind.Nvenc);

        // QSV：Intel MediaSDK/oneVPL 运行库可加载。
        if (BackendLoadable("mfx64.dll", "mfx.dll", "libmfx64.dll")) backends.Add(EncoderKind.Qsv);

        // AMF：AMD 运行库可加载。
        if (BackendLoadable("amfrt64.dll", "amfrt32.dll")) backends.Add(EncoderKind.Amf);

        // Media Foundation：平台 DLL 可加载即视为可用。
        if (BackendLoadable("mfplat.dll")) backends.Add(EncoderKind.MediaFoundation);

        // 软编是 ffmpeg 内置兜底，恒在。
        backends.Add(EncoderKind.Software);
        return backends;
    }

    private static bool BackendLoadable(params string[] dlls)
    {
        foreach (var dll in dlls)
        {
            IntPtr handle = IntPtr.Zero;
            try
            {
                handle = LoadLibrary(dll);
                if (handle != IntPtr.Zero) return true;
            }
            catch
            {
                // 单条 DLL 加载失败不影响其它后端探测
            }
            finally
            {
                if (handle != IntPtr.Zero) FreeLibrary(handle);
            }
        }

        return false;
    }

    private VideoMemoryInfo ProbeVram(List<AdapterInfo> adapters, int? ownerIndex)
    {
        // 主屏归属适配器的显存为准；归属未知时取第一块硬件适配器。读不到全置 0。
        AdapterInfo? target = null;
        if (ownerIndex is int owner && owner >= 0 && owner < adapters.Count) target = adapters[owner];
        else if (adapters.Count > 0) target = adapters[0];

        ulong budget = 0, current = 0, available = 0;
        if (target != null)
        {
            try
            {
                IntPtr factory = IntPtr.Zero;
                int hr = CreateDXGIFactory1(in IidDxgiFactory1, out factory);
                if (hr == 0)
                {
                    try
                    {
                        IntPtr factoryVtbl = Marshal.ReadIntPtr(factory);
                        var enumAdapters = Marshal.GetDelegateForFunctionPointer<EnumAdaptersDelegate>(
                            Marshal.ReadIntPtr(factoryVtbl, 7 * IntPtr.Size));
                        for (uint i = 0; ; i++)
                        {
                            if (enumAdapters(factory, i, out IntPtr adapter) != 0) break;
                            try
                            {
                                if (ReadLuid(adapter) != target.Luid) continue;
                                ReadVideoMemory(adapter, out budget, out current, out available);
                            }
                            finally
                            {
                                Marshal.Release(adapter);
                            }
                        }
                    }
                    finally
                    {
                        Marshal.Release(factory);
                    }
                }
            }
            catch
            {
                budget = current = available = 0;
            }
        }

        // 机器级占用单独取：DXGI 那条只给 per-process 用量，替不了"整机还剩多少"。
        ProbeMachineVram(target?.Luid, target?.DedicatedVideoMemoryBytes ?? 0, target?.Vendor == VendorCategory.Nvidia,
            out ulong machineUsed, out ulong machineTotal, out string machineSource);

        return new VideoMemoryInfo
        {
            BudgetBytes = budget,
            ProcessUsageBytes = current,
            AvailableForReservationBytes = available,
            MachineUsedBytes = machineUsed,
            MachineTotalBytes = machineTotal,
            MachineUsageSource = machineSource,
        };
    }

    /// <summary>
    /// 机器级显存占用。DXGI `CurrentUsage` 是 per-process 语义（2026-12-15 实测：整机已用 ~9GB 时读 0.00MB），
    /// 拿它算占用比永远接近 0，`HAGS + vram&gt;0.85 → high` 在真机上是死代码。这里分两级取真值：
    /// <list type="number">
    /// <item><b>NVML 单卡</b>（快，冷启动也只多几毫秒）：整机恰好 1 块 NVIDIA GPU 且主屏归属就是 NVIDIA 卡时，
    ///   device#0 就是这块卡，不存在"对错卡"的风险；口径与 nvidia-smi 一致。</item>
    /// <item><b>PDH</b> `\GPU Adapter Memory(*)\Dedicated Usage`（按 LUID 精确）：实例名本身就是
    ///   `luid_0x{High}_0x{Low}_phys_0`。代价是首次要拉起 GPU 性能计数器提供程序（本机实测 ~1.6s），
    ///   所以只在上一级给不出确定值时兜底，绝不放在建流路径上。</item>
    /// </list>
    /// 两级都拿不到就如实返回不可读，下游跳过水位判断。
    /// </summary>
    private void ProbeMachineVram(ulong? targetLuid, ulong dxgiDedicatedBytes, bool ownerIsNvidia,
        out ulong used, out ulong total, out string source)
    {
        used = total = 0;
        source = "不可读:未请求";

        if (targetLuid is not ulong luid)
        {
            source = "不可读:归属适配器未知";
            return;
        }

        if (ownerIsNvidia)
        {
            ProbeNvmlMachineVram(out used, out total, out source);
            if (used > 0 && total > 0) return;
        }

        // 走到这里说明主屏归属不是 NVIDIA（或 NVML 单卡判定不成立）→ 按 LUID 用 PDH 精确取。
        ProbePdhDedicatedUsage(luid, out used, out string pdhSource);
        if (used == 0)
        {
            source = pdhSource;
            used = 0;
            return;
        }

        ProbeNvmlTotal(out total, out string totalSource);
        if (total == 0)
        {
            total = dxgiDedicatedBytes;
            totalSource = total > 0 ? "DXGI DedicatedVideoMemory(总量)" : totalSource;
        }

        if (total == 0)
        {
            source = $"不可读:有占用 {used / (1024.0 * 1024.0):F0}MB 但拿不到总量（{totalSource}）";
            used = 0;
            return;
        }

        source = $"{pdhSource}+{totalSource}";
    }

    /// <summary>NVML 单卡口径的机器级占用：只有整机恰好 1 块 NVIDIA GPU 时才用（不会拿错卡）。</summary>
    private void ProbeNvmlMachineVram(out ulong used, out ulong total, out string source)
    {
        used = total = 0;
        source = "不可读:NVML 单卡未取到";
        IntPtr nvml = IntPtr.Zero;
        try
        {
            nvml = LoadLibrary("nvml.dll");
            if (nvml == IntPtr.Zero)
            {
                source = "不可读:nvml.dll 缺失";
                return;
            }

            var init = GetDelegate<NvmlInitDelegate>(nvml, "nvmlInit_v2") ?? GetDelegate<NvmlInitDelegate>(nvml, "nvmlInit");
            var getCount = GetDelegate<NvmlDeviceGetCountDelegate>(nvml, "nvmlDeviceGetCount_v2")
                           ?? GetDelegate<NvmlDeviceGetCountDelegate>(nvml, "nvmlDeviceGetCount");
            var getHandle = GetDelegate<NvmlDeviceGetHandleByIndexDelegate>(nvml, "nvmlDeviceGetHandleByIndex_v2")
                            ?? GetDelegate<NvmlDeviceGetHandleByIndexDelegate>(nvml, "nvmlDeviceGetHandleByIndex");
            var memV2 = GetDelegate<NvmlDeviceGetMemoryInfoV2Delegate>(nvml, "nvmlDeviceGetMemoryInfo_v2");
            var memV1 = GetDelegate<NvmlDeviceGetMemoryInfoDelegate>(nvml, "nvmlDeviceGetMemoryInfo");

            if (init == null || getCount == null || getHandle == null || (memV2 == null && memV1 == null))
            {
                source = "不可读:NVML 符号缺失";
                return;
            }

            if (init() != 0)
            {
                source = "不可读:nvmlInit 失败";
                return;
            }

            if (getCount(out uint count) != 0 || count == 0)
            {
                source = "不可读:无 NVML 设备";
                return;
            }

            if (count > 1)
            {
                // Windows 的 nvml.dll 不导出 nvmlDeviceGetLuid（本机实测 0x0），多卡时无法按 LUID 对齐 → 不猜。
                source = $"不可读:{count} 块 NVIDIA GPU 且无 nvmlDeviceGetLuid，无法按 LUID 对齐";
                return;
            }

            if (getHandle(0, out IntPtr handle) != 0)
            {
                source = "不可读:nvmlDeviceGetHandleByIndex 失败";
                return;
            }

            ReadNvmlMemory(memV2, memV1, handle, out used, out total, out source);
        }
        catch (Exception ex)
        {
            source = $"不可读:NVML {ex.GetType().Name}";
        }
        finally
        {
            if (nvml != IntPtr.Zero) FreeLibrary(nvml);
        }
    }

    private static void ReadNvmlMemory(NvmlDeviceGetMemoryInfoV2Delegate? memV2, NvmlDeviceGetMemoryInfoDelegate? memV1,
        IntPtr handle, out ulong used, out ulong total, out string source)
    {
        used = total = 0;
        IntPtr block = Marshal.AllocHGlobal(48);
        try
        {
            for (int z = 0; z < 48; z++) Marshal.WriteByte(block, z, 0);
            if (memV2 != null && memV2(handle, block) == 0)
            {
                total = (ulong)Marshal.ReadInt64(block, 0);   // total
                used = (ulong)Marshal.ReadInt64(block, 24);   // reserved(8) + free(16) + used(24)
                source = "NVML 机器级(单卡)";
            }
            else if (memV1 != null && memV1(handle, block) == 0)
            {
                total = (ulong)Marshal.ReadInt64(block, 0);   // total
                used = (ulong)Marshal.ReadInt64(block, 16);   // free(8) + used(16)
                source = "NVML 机器级(单卡,legacy)";
            }
            else
            {
                source = "不可读:nvmlDeviceGetMemoryInfo 失败";
            }

            if (total == 0 || used == 0) used = total = 0;
        }
        finally
        {
            Marshal.FreeHGlobal(block);
        }
    }

    /// <summary>PDH 读该 LUID 的机器级 Dedicated Usage（所有进程合计）。</summary>
    private static void ProbePdhDedicatedUsage(ulong luid, out ulong used, out string source)
    {
        used = 0;
        source = "不可读:PDH 未取到";
        IntPtr query = IntPtr.Zero;
        try
        {
            if (PdhOpenQueryW(null, UIntPtr.Zero, out query) != 0)
            {
                source = "不可读:PdhOpenQuery 失败";
                return;
            }

            // 英文计数器路径：中文系统上本地化名字会变，PdhAddEnglishCounterW 才是稳定入口。
            if (PdhAddEnglishCounterW(query, @"\GPU Adapter Memory(*)\Dedicated Usage", UIntPtr.Zero, out IntPtr counter) != 0)
            {
                source = "不可读:PDH 无 GPU Adapter Memory 计数器";
                return;
            }

            if (PdhCollectQueryData(query) != 0)
            {
                source = "不可读:PdhCollectQueryData 失败";
                return;
            }

            uint size = 0, count = 0;
            uint rc = PdhGetFormattedCounterArrayW(counter, PdhFmtLarge, ref size, out count, IntPtr.Zero);
            if (rc != PdhMoreData || size == 0)
            {
                source = $"不可读:PdhGetFormattedCounterArray 失败 rc=0x{rc:X}";
                return;
            }

            IntPtr buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                rc = PdhGetFormattedCounterArrayW(counter, PdhFmtLarge, ref size, out count, buffer);
                if (rc != 0)
                {
                    source = $"不可读:PdhGetFormattedCounterArray 二次失败 rc=0x{rc:X}";
                    return;
                }

                // PDH 实例名形如 luid_0x00000000_0x00017a7c_phys_0（十六进制小写）。
                string want = $"luid_0x{(uint)(luid >> 32):X8}_0x{(uint)(luid & 0xFFFFFFFF):X8}";
                ulong sum = 0;
                int hits = 0;
                int stride = Marshal.SizeOf<PdhCounterValueItem>();

                for (uint i = 0; i < count; i++)
                {
                    IntPtr item = buffer + (int)i * stride;
                    var entry = Marshal.PtrToStructure<PdhCounterValueItem>(item);
                    string name = entry.Name == IntPtr.Zero ? string.Empty : (Marshal.PtrToStringUni(entry.Name) ?? string.Empty);
                    if (name.IndexOf(want, StringComparison.OrdinalIgnoreCase) < 0) continue;

                    long value = Marshal.ReadInt64(item, IntPtr.Size + 8);
                    if (value < 0) continue;
                    sum += (ulong)value;
                    hits++;
                }

                if (hits == 0)
                {
                    source = $"不可读:PDH 实例里没有 {want}";
                    return;
                }

                used = sum;
                source = $"PDH:GPU Adapter Memory/Dedicated Usage({hits} 段合计)";
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch (Exception ex)
        {
            source = $"不可读:PDH {ex.GetType().Name}";
        }
        finally
        {
            if (query != IntPtr.Zero) PdhCloseQuery(query);
        }
    }

    /// <summary>NVML 取该机 NVIDIA GPU 的总显存；只有"整机恰好 1 块 NVIDIA GPU"时才可信。</summary>
    private void ProbeNvmlTotal(out ulong total, out string source)
    {
        total = 0;
        source = "不可读:NVML 总量未取到";
        IntPtr nvml = IntPtr.Zero;
        try
        {
            nvml = LoadLibrary("nvml.dll");
            if (nvml == IntPtr.Zero)
            {
                source = "不可读:nvml.dll 缺失";
                return;
            }

            var init = GetDelegate<NvmlInitDelegate>(nvml, "nvmlInit_v2") ?? GetDelegate<NvmlInitDelegate>(nvml, "nvmlInit");
            var getCount = GetDelegate<NvmlDeviceGetCountDelegate>(nvml, "nvmlDeviceGetCount_v2")
                           ?? GetDelegate<NvmlDeviceGetCountDelegate>(nvml, "nvmlDeviceGetCount");
            var getHandle = GetDelegate<NvmlDeviceGetHandleByIndexDelegate>(nvml, "nvmlDeviceGetHandleByIndex_v2")
                            ?? GetDelegate<NvmlDeviceGetHandleByIndexDelegate>(nvml, "nvmlDeviceGetHandleByIndex");
            var memV2 = GetDelegate<NvmlDeviceGetMemoryInfoV2Delegate>(nvml, "nvmlDeviceGetMemoryInfo_v2");
            var memV1 = GetDelegate<NvmlDeviceGetMemoryInfoDelegate>(nvml, "nvmlDeviceGetMemoryInfo");

            if (init == null || getCount == null || getHandle == null || (memV2 == null && memV1 == null))
            {
                source = "不可读:NVML 符号缺失";
                return;
            }

            if (init() != 0)
            {
                source = "不可读:nvmlInit 失败";
                return;
            }

            if (getCount(out uint count) != 0 || count == 0)
            {
                source = "不可读:无 NVML 设备";
                return;
            }

            if (count > 1)
            {
                source = $"不可读:{count} 块 NVIDIA GPU 且 Windows NVML 无 nvmlDeviceGetLuid，无法按 LUID 对齐总量";
                return;
            }

            if (getHandle(0, out IntPtr handle) != 0)
            {
                source = "不可读:nvmlDeviceGetHandleByIndex 失败";
                return;
            }

            IntPtr block = Marshal.AllocHGlobal(48);
            try
            {
                for (int z = 0; z < 48; z++) Marshal.WriteByte(block, z, 0);
                if (memV2 != null && memV2(handle, block) == 0)
                {
                    total = (ulong)Marshal.ReadInt64(block, 0);
                    source = "NVML 总量(单卡)";
                }
                else if (memV1 != null && memV1(handle, block) == 0)
                {
                    total = (ulong)Marshal.ReadInt64(block, 0);
                    source = "NVML 总量(单卡,legacy)";
                }
                else
                {
                    source = "不可读:nvmlDeviceGetMemoryInfo 失败";
                }
            }
            finally
            {
                Marshal.FreeHGlobal(block);
            }
        }
        catch (Exception ex)
        {
            source = $"不可读:NVML {ex.GetType().Name}";
        }
        finally
        {
            if (nvml != IntPtr.Zero) FreeLibrary(nvml);
        }
    }

    private static ulong ReadLuid(IntPtr adapter)
    {
        IntPtr vtbl = Marshal.ReadIntPtr(adapter);
        var getDesc = Marshal.GetDelegateForFunctionPointer<GetAdapterDescDelegate>(
            Marshal.ReadIntPtr(vtbl, 8 * IntPtr.Size));
        int size = Marshal.SizeOf<DxgiAdapterDesc>();
        IntPtr block = Marshal.AllocHGlobal(size);
        try
        {
            for (int z = 0; z < size; z++) Marshal.WriteByte(block, z, 0);
            getDesc(adapter, block);
            var desc = Marshal.PtrToStructure<DxgiAdapterDesc>(block);
            return PackLuid(desc.AdapterLuid);
        }
        finally
        {
            Marshal.FreeHGlobal(block);
        }
    }

    private static void ReadVideoMemory(IntPtr adapter, out ulong budget, out ulong current, out ulong available)
    {
        budget = current = available = 0;
        int qhr = QueryInterface(adapter, in IidDxgiAdapter3, out IntPtr adapter3);
        if (qhr != 0) return;
        try
        {
            IntPtr vtbl = Marshal.ReadIntPtr(adapter3);
            // IDXGIAdapter3 的槽位：12=RegisterHardwareContentProtectionTeardownStatusEvent、
            // 13=Unregister…、14=QueryVideoMemoryInfo。以前写成 12，等于把显存结构体当 HANDLE 传进去，
            // 还可能被驱动往空指针写 cookie——既读不到显存，又有踩内存的风险。
            var query = Marshal.GetDelegateForFunctionPointer<QueryVideoMemoryDelegate>(
                Marshal.ReadIntPtr(vtbl, 14 * IntPtr.Size));
            int size = Marshal.SizeOf<DxgiQueryVideoMemoryInfo>();
            IntPtr block = Marshal.AllocHGlobal(size);
            try
            {
                for (int z = 0; z < size; z++) Marshal.WriteByte(block, z, 0);
                // NodeIndex=0，本地段组=0；QueryVideoMemoryInfo 失败不抛，保持 0。
                query(adapter3, 0, 0, block);
                var info = Marshal.PtrToStructure<DxgiQueryVideoMemoryInfo>(block);
                budget = info.Budget;
                current = info.CurrentUsage;
                available = info.AvailableForReservation;
            }
            finally
            {
                Marshal.FreeHGlobal(block);
            }
        }
        finally
        {
            Marshal.Release(adapter3);
        }
    }

    private PowerTelemetry ProbePower()
    {
        IntPtr nvml = IntPtr.Zero;
        try
        {
            nvml = LoadLibrary("nvml.dll");
            if (nvml == IntPtr.Zero) return NotReadable();

            var init = GetDelegate<NvmlInitDelegate>(nvml, "nvmlInit_v2") ?? GetDelegate<NvmlInitDelegate>(nvml, "nvmlInit");
            var getHandle = GetDelegate<NvmlDeviceGetHandleByIndexDelegate>(nvml, "nvmlDeviceGetHandleByIndex_v2")
                            ?? GetDelegate<NvmlDeviceGetHandleByIndexDelegate>(nvml, "nvmlDeviceGetHandleByIndex");
            var powerUsage = GetDelegate<NvmlDeviceGetPowerUsageDelegate>(nvml, "nvmlDeviceGetPowerUsage");
            // 消费级驱动上 nvmlDeviceGetPowerLimit 常年 NVML_ERROR_NOT_SUPPORTED（已废弃），
            // 只认它就等于永远读不到上限、功耗墙那层永远跳过。按 新版→旧版 逐个试。
            var powerLimit = GetDelegate<NvmlDeviceGetPowerLimitDelegate>(nvml, "nvmlDeviceGetPowerManagementLimit")
                             ?? GetDelegate<NvmlDeviceGetPowerLimitDelegate>(nvml, "nvmlDeviceGetEnforcedPowerLimit")
                             ?? GetDelegate<NvmlDeviceGetPowerLimitDelegate>(nvml, "nvmlDeviceGetPowerLimit");
            var temperature = GetDelegate<NvmlDeviceGetTemperatureDelegate>(nvml, "nvmlDeviceGetTemperature");
            var throttle = GetDelegate<NvmlDeviceGetThrottleDelegate>(nvml, "nvmlDeviceGetCurrentClocksThrottleReasons");

            if (init == null || getHandle == null || powerUsage == null) return NotReadable();
            if (init() != 0) return NotReadable();
            if (getHandle(0, out IntPtr handle) != 0) return NotReadable();

            double? draw = null, limit = null, temp = null;
            string? throttleReason = null;

            if (powerUsage(handle, out uint mW) == 0) draw = mW / 1000.0;
            if (powerLimit != null && powerLimit(handle, out uint limitMw) == 0) limit = limitMw / 1000.0;
            if (temperature != null && temperature(handle, 0, out uint tempC) == 0) temp = tempC;
            if (throttle != null && throttle(handle, out ulong mask) == 0)
            {
                throttleReason = DescribeThrottle(mask);
            }

            return new PowerTelemetry
            {
                Readable = true,
                DrawWatts = draw,
                LimitWatts = limit,
                TemperatureC = temp,
                ThrottleReason = throttleReason,
            };
        }
        catch
        {
            return NotReadable();
        }
        finally
        {
            if (nvml != IntPtr.Zero) FreeLibrary(nvml);
        }
    }

    private static PowerTelemetry NotReadable() => new() { Readable = false };

    /// <summary>
    /// NVML 降频位掩码 → 可读原因。读不懂的位原样留 hex，别把"未知"说成"正常"。
    /// </summary>
    private static string DescribeThrottle(ulong mask)
    {
        if (mask == 0) return "none";

        var known = new List<string>(4);
        var table = new (ulong Bit, string Name)[]
        {
            (0x1, "gpu-idle"),
            (0x2, "app-clocks"),
            (0x4, "sw-power-cap"),
            (0x8, "hw-slowdown"),
            (0x10, "sync-boost"),
            (0x20, "sw-thermal"),
            (0x40, "hw-thermal"),
            (0x80, "hw-power-brake"),
            (0x100, "display-clock"),
        };

        ulong recognized = 0;
        foreach (var (bit, name) in table)
        {
            if ((mask & bit) == 0) continue;
            known.Add(name);
            recognized |= bit;
        }

        string text = known.Count == 0 ? "未知名" : string.Join(",", known);
        string extra = (mask & ~recognized) != 0 ? $"+未知名0x{mask & ~recognized:X}" : string.Empty;
        return $"0x{mask:X}({text}{extra})";
    }

    private static T? GetDelegate<T>(IntPtr module, string symbol) where T : Delegate
    {
        IntPtr addr = GetProcAddressInternal(module, symbol);
        return addr == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer<T>(addr);
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetProcAddress(IntPtr handle, [MarshalAs(UnmanagedType.LPStr)] string name);

    private static IntPtr GetProcAddressInternal(IntPtr module, string name) => GetProcAddress(module, name);

    private static bool TryReadHags()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\GraphicsDrivers");
            if (key?.GetValue("HwSchMode") is int mode) return mode == 2;
            return false;
        }
        catch
        {
            return false;
        }
    }

    private SessionInfo ProbeSession(int? ownerIndex, List<AdapterInfo> adapters, List<(int AdapterIndex, IntPtr Output, string DeviceName)> outputs)
    {
        bool remote = false;
        try { remote = GetSystemMetrics((int)SmRemoteSession) != 0; } catch { remote = false; }

        bool virtualSession = false;
        try { virtualSession = LanRemote.Agent.SystemTools.VirtualScreen.Active; } catch { virtualSession = false; }

        int w = 0, h = 0;
        try
        {
            if (ownerIndex is int owner && owner >= 0 && owner < adapters.Count)
            {
                var ownerOutput = outputs.FirstOrDefault(o => o.AdapterIndex == owner);
                if (ownerOutput.Output != IntPtr.Zero)
                {
                    TryReadPhysicalSize(adapters[owner], ownerOutput.Output, out w, out h);
                }
            }
        }
        catch
        {
            w = h = 0;
        }

        return new SessionInfo
        {
            IsRemoteSession = remote,
            IsVirtualDisplaySession = virtualSession,
            PhysicalWidth = w,
            PhysicalHeight = h,
        };
    }

    private void TryReadPhysicalSize(AdapterInfo adapter, IntPtr output, out int width, out int height)
    {
        width = 0;
        height = 0;
        IntPtr device = IntPtr.Zero, context = IntPtr.Zero, dup = IntPtr.Zero, output1 = IntPtr.Zero, resource = IntPtr.Zero, texture = IntPtr.Zero;
        bool acquired = false;
        try
        {
            const uint d3d11SdkVersion = 7;
            const uint bgrabSupport = 0x20;
            const uint driverTypeHardware = 1;
            // 设备由运行时选硬件 GPU（与 NvencProbe 实测一致：显式传 adapter 会 E_INVALIDARG）。
            int hr = D3D11CreateDevice(IntPtr.Zero, driverTypeHardware, IntPtr.Zero, bgrabSupport,
                IntPtr.Zero, 0, d3d11SdkVersion, out device, out _, out context);
            if (hr != 0) return;

            if (QueryInterface(output, in IidDxgiOutput1, out output1) != 0) return;
            IntPtr vtbl = Marshal.ReadIntPtr(output1);
            var duplicate = Marshal.GetDelegateForFunctionPointer<DuplicateOutputDelegate>(
                Marshal.ReadIntPtr(vtbl, 22 * IntPtr.Size));
            if (duplicate(output1, device, out dup) != 0) return;

            var acquire = Marshal.GetDelegateForFunctionPointer<AcquireNextFrameDelegate>(
                Marshal.ReadIntPtr(Marshal.ReadIntPtr(dup), 8 * IntPtr.Size));
            IntPtr frameInfo = Marshal.AllocHGlobal(64);
            try
            {
                // 等帧是整条探测里唯一会阻塞的一步（桌面不动就没有新帧）。200ms 足够拿到尺寸，
                // 又能把最坏耗时压住；真正兜底的是接线层的"探测整体超时"。
                if (acquire(dup, 200, frameInfo, out resource) != 0) return;
                acquired = true;
                if (QueryInterface(resource, in IidTexture2D, out texture) != 0) return;
                var getDesc = Marshal.GetDelegateForFunctionPointer<GetTexture2DDescDelegate>(
                    Marshal.ReadIntPtr(Marshal.ReadIntPtr(texture), 10 * IntPtr.Size));
                int size = Marshal.SizeOf<D3D11Texture2DDesc>();
                IntPtr block = Marshal.AllocHGlobal(size);
                try
                {
                    getDesc(texture, block);
                    var tdesc = Marshal.PtrToStructure<D3D11Texture2DDesc>(block);
                    width = (int)tdesc.Width;
                    height = (int)tdesc.Height;
                }
                finally
                {
                    Marshal.FreeHGlobal(block);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(frameInfo);
            }
        }
        catch
        {
            width = height = 0;
        }
        finally
        {
            if (texture != IntPtr.Zero) Marshal.Release(texture);
            if (resource != IntPtr.Zero) Marshal.Release(resource);
            if (dup != IntPtr.Zero)
            {
                // 只有真的拿到过帧才 ReleaseFrame；没持帧就调用会返回错误码并被吞掉，白白多一次 COM 往返。
                if (acquired)
                {
                    var release = Marshal.GetDelegateForFunctionPointer<ReleaseFrameDelegate>(
                        Marshal.ReadIntPtr(Marshal.ReadIntPtr(dup), 14 * IntPtr.Size));
                    release(dup);
                }

                Marshal.Release(dup);
            }
            if (output1 != IntPtr.Zero) Marshal.Release(output1);
            if (context != IntPtr.Zero) Marshal.Release(context);
            if (device != IntPtr.Zero) Marshal.Release(device);
        }
    }

    private static int QueryInterface(IntPtr comObj, in Guid riid, out IntPtr ppv)
    {
        IntPtr vtbl = Marshal.ReadIntPtr(comObj);
        var qi = Marshal.GetDelegateForFunctionPointer<QueryInterfaceDelegate>(Marshal.ReadIntPtr(vtbl, 0));
        return qi(comObj, in riid, out ppv);
    }

    private static ulong PackLuid(long adapterLuid)
    {
        unchecked
        {
            uint low = (uint)(adapterLuid & 0xFFFFFFFF);
            int high = (int)(adapterLuid >> 32);
            return ((ulong)(uint)high << 32) | low;
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlInitDelegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetHandleByIndexDelegate(uint index, out IntPtr handle);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetPowerUsageDelegate(IntPtr handle, out uint powerMilliwatts);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetPowerLimitDelegate(IntPtr handle, out uint powerLimitMilliwatts);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetTemperatureDelegate(IntPtr handle, uint sensor, out uint tempC);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetThrottleDelegate(IntPtr handle, out ulong mask);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetCountDelegate(out uint count);
    /// <summary>nvmlDeviceGetMemoryInfo_v2(nvmlDevice_t, nvmlMemory_v2_t*)：total/reserved/free/used 四个 ull。</summary>
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetMemoryInfoV2Delegate(IntPtr handle, IntPtr info);
    /// <summary>nvmlDeviceGetMemoryInfo(nvmlDevice_t, nvmlMemory_t*)：total/free/used 三个 ull。</summary>
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetMemoryInfoDelegate(IntPtr handle, IntPtr info);
}
