using System.Runtime.InteropServices;

namespace LanRemote.Agent.Encoding;

/// <summary>
/// 适配器身份类别——<b>只由 LUID 取证</b>得出，不看描述名、不看显存大小。
///
/// 为什么必须换证据（2026-12-15 真机）：MuMu / GameViewer 这类 IddCx 虚拟屏驱动在 DXGI 里
/// 直接冒用主机显卡的 Description 和 DedicatedVideoMemory，一块 RTX 5070 被枚举成三块"5070"。
/// 按名字或显存判断永远分不开；而根枚举设备（`ROOT\DISPLAY\…`）在系统设备树上与 PCI 设备是两个物种，
/// 这才是可复现的判据。
/// </summary>
public enum AdapterIdentityKind
{
    /// <summary>没有拿到取证（查询失败/系统不支持）——下游只能保守处理，不许据此断言"物理"或"虚拟"。</summary>
    Unknown,

    /// <summary>根枚举设备（`ROOT\…` / `SWD\…`）：IddCx 虚拟屏、基础渲染驱动一类的软件设备。</summary>
    RootEnumerated,

    /// <summary>PCI 设备（`PCI\…`）：真实插在总线上的显卡。</summary>
    PciDevice,
}

/// <summary>一次 LUID 取证的结果（纯数据，无 IO）。</summary>
public sealed class AdapterIdentity
{
    public const string UnknownSource = "不可读";
    public const string AdapterNameSource = "QDC:GET_ADAPTER_NAME";

    /// <summary>判定类别。</summary>
    public AdapterIdentityKind Kind { get; init; }

    /// <summary>取证原文（设备接口路径），日志/协议里原样带出，便于复盘。</summary>
    public string DevicePath { get; init; } = string.Empty;

    /// <summary>取证来源。</summary>
    public string Source { get; init; } = UnknownSource;

    /// <summary>从 PCI 路径里解析出的 VEN_xxxx（有则以它为准，DXGI 的 VendorId 可能被冒充）。</summary>
    public uint? PciVendorId { get; init; }

    /// <summary>没有证据时的占位。</summary>
    public static AdapterIdentity None(string reason) => new() { Kind = AdapterIdentityKind.Unknown, Source = reason };
}

/// <summary>
/// 身份取证 + 角色分类。<see cref="Parse"/> 与 <see cref="Classify"/> 都是纯函数，单测直接喂字符串。
/// </summary>
public static class AdapterIdentityClassifier
{
    /// <summary>把设备接口路径解析成身份类别。</summary>
    public static AdapterIdentity Parse(string? devicePath, string source)
    {
        if (string.IsNullOrWhiteSpace(devicePath)) return AdapterIdentity.None(source);

        string path = devicePath.Trim();
        // 根枚举：ROOT\DISPLAY\0000（IddCx 虚拟屏）、ROOT\BASICRENDER\…（WARP）、SWD\…（软件设备）
        if (ContainsSegment(path, "ROOT") || ContainsSegment(path, "SWD"))
        {
            return new AdapterIdentity
            {
                Kind = AdapterIdentityKind.RootEnumerated,
                DevicePath = path,
                Source = source,
                PciVendorId = TryParseVendorId(path),
            };
        }

        if (ContainsSegment(path, "PCI"))
        {
            return new AdapterIdentity
            {
                Kind = AdapterIdentityKind.PciDevice,
                DevicePath = path,
                Source = source,
                PciVendorId = TryParseVendorId(path),
            };
        }

        return new AdapterIdentity
        {
            Kind = AdapterIdentityKind.Unknown,
            DevicePath = path,
            Source = source,
            PciVendorId = TryParseVendorId(path),
        };
    }

    /// <summary>
    /// 角色分类。证据优先级：DXGI SOFTWARE 标记 → 身份类别 → 厂商（只在 PCI 证据下才用厂商分核显/独显）。
    /// 没有证据时按厂商落"物理"，但 <see cref="AdapterInfo.IdentitySource"/> 会如实写"不可读"，
    /// 让日志能看出这是"没证据的默认"，而不是"判过了"。
    /// </summary>
    public static (AdapterRole Role, bool IsVirtualDisplay, bool IsSoftwareAdapter) Classify(
        AdapterIdentity identity, uint dxgiVendorId, bool dxgiSoftwareFlag)
    {
        if (dxgiSoftwareFlag) return (AdapterRole.Software, false, true);

        uint vendorId = identity.PciVendorId ?? dxgiVendorId;

        if (identity.Kind == AdapterIdentityKind.RootEnumerated)
        {
            return (AdapterRole.Virtual, true, false);
        }

        var vendor = VendorMap.FromVendorId(vendorId);
        var physicalRole = vendor == VendorCategory.Intel ? AdapterRole.PhysicalIntegrated : AdapterRole.PhysicalDiscrete;
        return (physicalRole, false, false);
    }

    private static bool ContainsSegment(string path, string segment)
    {
        // 设备接口路径形如 \\?\PCI#VEN_10DE&DEV_… 或 \\?\ROOT#DISPLAY#0000#…
        int idx = path.IndexOf(segment, StringComparison.OrdinalIgnoreCase);
        while (idx >= 0)
        {
            bool leftOk = idx == 0 || path[idx - 1] is '\\' or '#' or '?' or '/';
            int after = idx + segment.Length;
            bool rightOk = after >= path.Length || path[after] is '#' or '\\' or '/' or '&';
            if (leftOk && rightOk) return true;
            idx = path.IndexOf(segment, idx + 1, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static uint? TryParseVendorId(string path)
    {
        int idx = path.IndexOf("VEN_", StringComparison.OrdinalIgnoreCase);
        if (idx < 0 || idx + 8 > path.Length) return null;

        string hex = path.Substring(idx + 4, 4);
        return uint.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out uint id) ? id : null;
    }
}

/// <summary>
/// 按 LUID 做身份取证：`DisplayConfigGetDeviceInfo(DISPLAYCONFIG_DEVICE_INFO_GET_ADAPTER_NAME)`。
///
/// 选它而不是 `QueryDisplayConfig` 路径枚举，是因为它只吃 LUID：不要求该适配器上挂着活动的显示器
/// （笔记本第二块独显、离线的虚拟屏也能查），也不依赖任何名字字符串。
/// </summary>
public sealed class DisplayAdapterIdentityProbe
{
    private const uint GetAdapterName = 4; // DISPLAYCONFIG_DEVICE_INFO_GET_ADAPTER_NAME

    /// <summary>用打包 LUID 查身份。查不到返回 <see cref="AdapterIdentityKind.Unknown"/> 并带原因。</summary>
    public AdapterIdentity Query(ulong packedLuid)
    {
        try
        {
            var packet = new DisplayConfigAdapterName
            {
                Type = GetAdapterName,
                Size = (uint)Marshal.SizeOf<DisplayConfigAdapterName>(),
                AdapterId = new LuidParts
                {
                    LowPart = (uint)(packedLuid & 0xFFFFFFFF),
                    HighPart = (int)(packedLuid >> 32),
                },
                Id = 0,
                AdapterDevicePath = string.Empty,
            };

            int hr = DisplayConfigGetDeviceInfo(ref packet);
            if (hr != 0)
            {
                return AdapterIdentity.None($"{AdapterIdentity.UnknownSource}:GET_ADAPTER_NAME hr=0x{hr:X8}");
            }

            return AdapterIdentityClassifier.Parse(packet.AdapterDevicePath, AdapterIdentity.AdapterNameSource);
        }
        catch (Exception ex)
        {
            return AdapterIdentity.None($"{AdapterIdentity.UnknownSource}:{ex.GetType().Name}");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LuidParts
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayConfigAdapterName
    {
        public uint Type;
        public uint Size;
        public LuidParts AdapterId;
        public uint Id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string AdapterDevicePath;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int DisplayConfigGetDeviceInfo(ref DisplayConfigAdapterName packet);
}
