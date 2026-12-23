using System.Runtime.InteropServices;
using LanRemote.Shared;

namespace LanRemote.Agent.Capture;

/// <summary>一条显示输出的身份与能力：是哪块物理面板、还是哪家虚拟屏驱动。</summary>
public sealed record DisplayTarget(
    string DeviceName,
    string Adapter,
    string MonitorId,
    bool Virtual,
    int CurrentHz,
    int MaxHz,
    uint StateFlags = 0)   // EnumDisplayDevices 的 StateFlags：0x0 = 设备在但完全没初始化进桌面（未 arrival）
{
    public string Kind => Virtual ? "虚拟" : "物理";

    /// <summary>驱动是否已把这块输出的 target 上报给系统（false 时任何 SetDisplayConfig 都会被拒）。
    /// 注意：被摘出桌面的虚拟屏适配器 StateFlags 正常就是 0x0，不能拿它当"未 arrival"；
    /// 真正的判据是下面能枚举到它自己的显示器节点（MTT1337）——实测 MENGYAN 上
    /// \\.\DISPLAY60 flags=0x0 但显示器 MTT1337 flags=0x2 正常上报，旧判据把"摘出桌面"误判成
    /// "驱动未上报"，于是永远去重启设备而不去接拓扑。</summary>
    public bool Arrived => MonitorId.Length > 0 || (StateFlags & 0x1) != 0;

    public override string ToString() => $"{DeviceName} 显示器名={(MonitorId.Length > 0 ? MonitorId : "?")} 类型={Kind}";
}

/// <summary>
/// 显示器输出身份识别：区分物理面板与虚拟屏驱动（MTT / OrayIdd / GameViewer / MuMu / IddCx 等），
/// 并按真读数给当前刷新率与可支持最高刷新率。
/// 2026-12-16 现场：被控端把 MTT1337 虚拟屏（2560×1600@60）当成主屏抓走，物理 240Hz 面板
/// （TMX1601，当时 1360×768@144）根本没被采，于是"请求 120fps 只能到 60"，且控制端看到的
/// 是被控端桌面而不是用户前台。识别与选屏都必须按"物理优先"重排。
/// </summary>
public static class DisplayDevices
{
    private const int ENUM_CURRENT_SETTINGS = -1;
    private const uint EDD_GET_DEVICE_INTERFACE_NAME = 0x1;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAY_DEVICE
    {
        public int cb;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceString;

        public int StateFlags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceID;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceKey;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public uint dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public uint dmDisplayOrientation;
        public uint dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
        public uint dmICMMethod;
        public uint dmICMIntent;
        public uint dmMediaType;
        public uint dmDitherType;
        public uint dmReserved1;
        public uint dmReserved2;
        public uint dmPanningWidth;
        public uint dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevicesW(string? device, uint devNum, ref DISPLAY_DEVICE info, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsW(string deviceName, int modeNum, ref DEVMODE devMode);

    /// <summary>
    /// 虚拟屏驱动关键字表。命中适配器描述或显示器硬件 ID 即判为虚拟屏。
    /// 之所以按关键字而不是"有没有 EDID"：用户机上同时装了 5 个虚拟显示适配器
    /// （MTT、OrayIdd、GameViewer、MuMu、Virtual Display Driver 3840×2160@144），
    /// 其中有些会伪造 EDID，只看 EDID 会再次抓错。
    /// </summary>
    private static readonly string[] VirtualKeywords =
    {
        "virtual", "idd", "mtt", "oray", "gameviewer", "mumu", "spacedesk", "usbmmidd",
        "parsec", "todesk", "teamviewer", "sunshine", "displaylink", "mirror",
        "remote display", "basic display", "amyuni", "dameware", "kiwi",
    };

    public static bool LooksVirtual(string adapter, string monitorId)
    {
        string both = $"{adapter} {monitorId}".ToLowerInvariant();
        foreach (var kw in VirtualKeywords)
        {
            if (both.Contains(kw, StringComparison.Ordinal)) return true;
        }

        return false;
    }

    /// <summary>当前实际刷新率（ENUM_CURRENT_SETTINGS 真读；读不到返回 0）。</summary>
    public static int CurrentHz(string deviceName)
    {
        try
        {
            var dm = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
            if (EnumDisplaySettingsW(deviceName, ENUM_CURRENT_SETTINGS, ref dm)
                && dm.dmDisplayFrequency is > 0 and < 1000)
            {
                return (int)dm.dmDisplayFrequency;
            }
        }
        catch
        {
            // 读不到就是未知，交给调用方按 0 处理
        }

        return 0;
    }

    /// <summary>这块输出支持的最高刷新率（扫全部模式取最大值；读不到返回 0）。</summary>
    public static int MaxHz(string deviceName)
    {
        int best = 0;
        foreach (var m in Modes(deviceName))
        {
            if (m.Hz > best) best = m.Hz;
        }

        return best;
    }

    /// <summary>这块输出的完整模式表（宽 × 高 × 刷新率，去重）。读回值才是真依据，不信配置文件文本。</summary>
    public static List<(int W, int H, int Hz)> Modes(string deviceName)
    {
        var list = new List<(int, int, int)>();
        try
        {
            for (int i = 0; i < 1024; i++)
            {
                var dm = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
                if (!EnumDisplaySettingsW(deviceName, i, ref dm)) break;
                int w = (int)dm.dmPelsWidth, h = (int)dm.dmPelsHeight, hz = (int)dm.dmDisplayFrequency;
                if (w <= 0 || h <= 0 || hz is <= 0 or >= 1000) continue;
                if (!list.Contains((w, h, hz))) list.Add((w, h, hz));
            }
        }
        catch
        {
            // 半途失败返回已拿到的
        }

        return list;
    }

    /// <summary>枚举显示输出；<paramref name="includeDetached"/>=true 时把"驱动在、但没挂桌面"的输出也列出来
    /// （自建虚拟屏刚重启完就是这种状态：设备存在、模式表可读、但不在拓扑里）。</summary>
    public static List<DisplayTarget> Enumerate(bool includeDetached = false)
    {
        var list = new List<DisplayTarget>();
        try
        {
            for (uint i = 0; ; i++)
            {
                var dd = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
                if (!EnumDisplayDevicesW(null, i, ref dd, EDD_GET_DEVICE_INTERFACE_NAME)) break;
                if (string.IsNullOrEmpty(dd.DeviceName)) continue;

                // 只认真正挂在桌面上的输出（镜像驱动不参与抓屏目标）
                const int ATTACHED = 0x1, MIRROR = 0x8;
                if (!includeDetached && (dd.StateFlags & ATTACHED) == 0) continue;
                if ((dd.StateFlags & MIRROR) != 0) continue;

                string monitorId = string.Empty;
                var mon = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
                if (EnumDisplayDevicesW(dd.DeviceName, 0, ref mon, EDD_GET_DEVICE_INTERFACE_NAME))
                {
                    monitorId = mon.DeviceID ?? string.Empty;
                }

                string adapter = dd.DeviceString ?? string.Empty;
                list.Add(new DisplayTarget(
                    dd.DeviceName,
                    adapter,
                    monitorId,
                    LooksVirtual(adapter, monitorId),
                    CurrentHz(dd.DeviceName),
                    MaxHz(dd.DeviceName),
                    (uint)dd.StateFlags));
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"显示器身份枚举异常：{ex.Message}");
        }

        return list;
    }

    /// <summary>按设备名查身份（\\.\DISPLAYn）；查不到返回 null。</summary>
    public static DisplayTarget? Find(string? deviceName)
    {
        if (string.IsNullOrEmpty(deviceName)) return null;
        return Enumerate().FirstOrDefault(t =>
            string.Equals(t.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase));
    }
}
