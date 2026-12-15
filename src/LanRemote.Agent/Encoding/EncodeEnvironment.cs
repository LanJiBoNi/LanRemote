namespace LanRemote.Agent.Encoding;

/// <summary>
/// GPU 厂商类别。只能由 <see cref="VendorMap.FromVendorId"/> 按 VendorId 映射得到，
/// 禁止用适配器描述名字符串（"NVIDIA"/"AMD" 等）去推断厂商。
/// </summary>
public enum VendorCategory
{
    Other,
    Nvidia,
    Amd,
    Intel,
}

/// <summary>
/// 适配器在本链路里的角色。探测器给保守分类；测试夹具可直接指定。
/// 注意：这个分类只用于"采集/编码落在哪块卡"的决策标签，不绑定任何具体型号。
/// </summary>
public enum AdapterRole
{
    /// <summary>独立物理显卡（探测证据：非软件、非虚拟显示）。</summary>
    PhysicalDiscrete,

    /// <summary>集成/核显（探测证据：非软件、非虚拟显示，且为典型核显厂商）。</summary>
    PhysicalIntegrated,

    /// <summary>虚拟显示适配器（IddCx / 虚拟屏驱动）。</summary>
    Virtual,

    /// <summary>软件渲染适配器（DXGI_ADAPTER_FLAG_SOFTWARE）。</summary>
    Software,
}

/// <summary>真实探测到存在的硬件编码后端。存在性按加载/枚举实测，不按型号推断。</summary>
public enum EncoderKind
{
    Nvenc,
    Qsv,
    Amf,
    MediaFoundation,
    Software,
}

/// <summary>
/// 一块 DXGI 适配器的探测结果（纯数据，无行为、无 IO）。
/// </summary>
public sealed class AdapterInfo
{
    /// <summary>LUID（LowPart 与 HighPart 打包为 ulong），DDA 锁适配器只认它。</summary>
    public ulong Luid { get; init; }

    /// <summary>厂商类别（由 VendorId 映射）。</summary>
    public VendorCategory Vendor { get; init; }

    /// <summary>原始 VendorId（仅协议/诊断用途，不参与路径选择）。</summary>
    public uint VendorId { get; init; }

    /// <summary>专用显存字节数。</summary>
    public ulong DedicatedVideoMemoryBytes { get; init; }

    /// <summary>是否 <see cref="DXGI_ADAPTER_FLAG_SOFTWARE"/>。</summary>
    public bool IsSoftwareAdapter { get; init; }

    /// <summary>是否虚拟显示适配器。</summary>
    public bool IsVirtualDisplay { get; init; }

    /// <summary>链路角色分类。</summary>
    public AdapterRole Role { get; init; }

    /// <summary>适配器描述（仅诊断/日志用途，禁止拿来推断厂商或选路径）。</summary>
    public string Description { get; init; } = string.Empty;

    /// <summary>
    /// 身份取证原文：`DisplayConfigGetDeviceInfo(GET_ADAPTER_NAME)` 按 LUID 查到的设备接口路径，
    /// 例如 `\\?\PCI#VEN_10DE&amp;DEV_2F04…` 或 `\\?\ROOT#DISPLAY#0000#…`。只做取证/日志。
    /// </summary>
    public string DevicePath { get; init; } = string.Empty;

    /// <summary>身份取证来源（`QDC:GET_ADAPTER_NAME` / `不可读`），用来区分"判出来了"和"没证据"。</summary>
    public string IdentitySource { get; init; } = AdapterIdentity.UnknownSource;

    /// <summary>身份类别（由设备路径判定；<see cref="AdapterIdentityKind.Unknown"/> = 没有证据）。</summary>
    public AdapterIdentityKind Identity { get; init; }
}

/// <summary>
/// IDXGIAdapter3::QueryVideoMemoryInfo 的结果 + 机器级显存占用。
///
/// 这里必须分清两个完全不同的量（2026-12-15 真机取证结论）：
/// <list type="bullet">
/// <item><see cref="ProcessUsageBytes"/> = DXGI `CurrentUsage`，语义是**本进程**占用了多少显存。
///   被控端进程不建 D3D 设备时它恒为 0；分配 512MB 后才跳到 7.36MB（实测）。所以拿它算
///   "整机显存占用比"永远是 0，那条 `HAGS 开 + vram&gt;0.85 → high` 保护等于死代码。</item>
/// <item><see cref="MachineUsedBytes"/>/<see cref="MachineTotalBytes"/> = 机器级占用，来自 NVML
///   （按 LUID 对齐到同一块卡），这才是"整机还剩多少显存"的真值。</item>
/// </list>
/// 机器级读不到时 <see cref="MachineUsageReadable"/> 为 false，决策层必须跳过显存水位判断、不猜。
/// </summary>
public sealed class VideoMemoryInfo
{
    /// <summary>DXGI 给本进程的本地段预算（Budget）。</summary>
    public ulong BudgetBytes { get; init; }

    /// <summary>本进程占用的本地显存（DXGI CurrentUsage，per-process）。</summary>
    public ulong ProcessUsageBytes { get; init; }

    /// <summary>机器级已用显存（NVML；不可读为 0）。</summary>
    public ulong MachineUsedBytes { get; init; }

    /// <summary>机器级显存总量（NVML；不可读为 0）。</summary>
    public ulong MachineTotalBytes { get; init; }

    /// <summary>机器级占用的来源说明（`NVML:LUID匹配` / `不可读:原因`），写进自证链。</summary>
    public string MachineUsageSource { get; init; } = "不可读";

    /// <summary>机器级占用量是否可信（true 才能拿来判水位）。</summary>
    public bool MachineUsageReadable => MachineTotalBytes > 0 && MachineUsedBytes > 0;

    /// <summary>机器级占用比 0..1；不可读为 null（下游必须跳过判断，不许当成 0）。</summary>
    public double? MachineUsageRatio =>
        MachineTotalBytes == 0 ? null : (double)MachineUsedBytes / MachineTotalBytes;

    public ulong AvailableForReservationBytes { get; init; }
}

/// <summary>功耗/温度遥测。读不到时 <see cref="Readable"/> 为 false，下游必须跳过功耗墙，不报错、不阻塞。</summary>
public sealed class PowerTelemetry
{
    /// <summary>true = NVML 可读；false = 缺失/读不到，下列数值一律为 null。</summary>
    public bool Readable { get; init; }

    public double? DrawWatts { get; init; }
    public double? LimitWatts { get; init; }
    public double? TemperatureC { get; init; }

    /// <summary>降频原因（NVML throttle reasons 位掩码的可读描述）；未知为 null。</summary>
    public string? ThrottleReason { get; init; }
}

/// <summary>会话侧探测结果。</summary>
public sealed class SessionInfo
{
    /// <summary>是否 RDP / 远程会话。</summary>
    public bool IsRemoteSession { get; init; }

    /// <summary>是否处于虚拟显示会话。</summary>
    public bool IsVirtualDisplaySession { get; init; }

    /// <summary>活动桌面物理像素宽（以 DuplicateOutput 纹理尺寸为准；读不到为 0）。</summary>
    public int PhysicalWidth { get; init; }

    /// <summary>活动桌面物理像素高（以 DuplicateOutput 纹理尺寸为准；读不到为 0）。</summary>
    public int PhysicalHeight { get; init; }
}

/// <summary>
/// 一次环境探测的完整快照（纯数据对象，无行为、无 IO）。
/// 探测失败时由兜底构造器给出最保守形态：<see cref="ProbeFailed"/>=true，
/// 决策层必须落到 gdigrab + 软编，会话照常建立，只记一条 <see cref="DegradeReason"/>。
/// </summary>
public sealed class EncodeEnvironment
{
    /// <summary>枚举到的全部适配器（含软件/虚拟显示；决策层按角色过滤）。</summary>
    public List<AdapterInfo> Adapters { get; init; } = new();

    /// <summary>主屏挂在第几块适配器上（DXGI Output 归属判定）；未知为 null。</summary>
    public int? DisplayOwnerAdapterIndex { get; init; }

    /// <summary>实测存在的编码后端（探测顺序即候选顺序）。</summary>
    public List<EncoderKind> EncoderBackends { get; init; } = new();

    public VideoMemoryInfo Vram { get; init; } = new();

    public PowerTelemetry Power { get; init; } = new();

    /// <summary>注册表 HwSchMode 读到的 HAGS 开关；读不到按 false。</summary>
    public bool Hags { get; init; }

    public SessionInfo Session { get; init; } = new();

    /// <summary>探测是否走了兜底（异常/超时/空结果）。</summary>
    public bool ProbeFailed { get; set; }

    /// <summary>降级原因（仅一条，供日志条目）。</summary>
    public string? DegradeReason { get; set; }

    /// <summary>构造最保守的兜底环境：无适配器、无硬件后端、标记探测失败。</summary>
    public static EncodeEnvironment Conservative(string reason) => new()
    {
        ProbeFailed = true,
        DegradeReason = reason,
        EncoderBackends = new List<EncoderKind> { EncoderKind.Software },
    };
}

/// <summary>
/// 厂商 VendorId 映射表（协议常量，允许存在）。
/// 仅用于把 VendorId 翻译成分类标签；严禁据此"固定选某条路径"。
/// </summary>
public static class VendorMap
{
    public const uint Nvidia = 0x10DE;
    public const uint Amd = 0x1002;
    public const uint Intel = 0x8086;

    public static VendorCategory FromVendorId(uint vendorId) => vendorId switch
    {
        Nvidia => VendorCategory.Nvidia,
        Amd => VendorCategory.Amd,
        Intel => VendorCategory.Intel,
        _ => VendorCategory.Other,
    };
}
