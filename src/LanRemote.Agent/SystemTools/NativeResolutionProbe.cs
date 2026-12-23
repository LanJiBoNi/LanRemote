using System.Runtime.InteropServices;
using LanRemote.Agent.Capture;
using LanRemote.Shared;
using LanRemote.Shared.Video;

namespace LanRemote.Agent.SystemTools;

/// <summary>
/// 会话首次在物理屏未激活虚拟屏时，对物理主输出取一次原生分辨率快照。
/// 以 ENUM_REGISTRY_SETTINGS（持久化模式）为准、ENUM_CURRENT_SETTINGS（当前会话）为辅；
/// 两者不一致时记两条 Warn，仍以注册表为准。只存像素宽高 + 设备名 + 来源 + 时刻，不落协议、不写注册表。
/// </summary>
public static class NativeResolutionProbe
{
    private const int ENUM_CURRENT_SETTINGS = -1;
    private const int ENUM_REGISTRY_SETTINGS = -2;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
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
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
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

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool EnumDisplaySettings(string? deviceName, int modeNum, ref DEVMODE devMode);

    /// <summary>
    /// 取物理输出的原生快照；取不到（无输出 / 两种模式都读失败）返回 null，由门控降级为 NativeUnknown。
    /// 选屏铁律：只看物理面板（虚拟屏驱动一律跳过），因为虚拟屏经常被设成主屏且只有 60Hz，
    /// 2026-12-16 现场就是拿虚拟屏的 60Hz 当成物理面板上限，把 120 档直接判死。
    /// 取值铁律：以 ENUM_CURRENT_SETTINGS（当前会话真读数）为准，注册表只作旁证。
    /// </summary>
    public static NativeSnapshot? CapturePrimary()
    {
        var monitors = Monitors.Enumerate();
        // Monitors.Enumerate 已按"物理优先"排序，这里再显式过滤一次，避免顺序被别处改动时又抓错
        var physical = monitors.Where(m => !m.Virtual).ToList();
        var primary = physical.FirstOrDefault(m => m.Primary) ?? physical.FirstOrDefault();
        if (primary is null)
        {
            var any = monitors.FirstOrDefault();
            if (any is not null)
            {
                Log.Warn($"原生分辨率快照：系统里没有任何物理输出，只有虚拟屏（{any.Adapter} {any.Name} "
                         + $"{any.Width}×{any.Height}@{any.Hz}Hz），按虚拟屏能力取值");
            }

            primary = any;
        }

        if (primary is null) return null;

        var registry = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
        var current = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
        bool regOk = EnumDisplaySettings(primary.Name, ENUM_REGISTRY_SETTINGS, ref registry);
        bool curOk = EnumDisplaySettings(primary.Name, ENUM_CURRENT_SETTINGS, ref current);
        if (!regOk && !curOk) return null;

        DEVMODE dm;
        string source;
        if (curOk && current.dmPelsWidth > 0 && current.dmPelsHeight > 0)
        {
            dm = current;
            source = "current";
            if (regOk &&
                (registry.dmPelsWidth != current.dmPelsWidth || registry.dmPelsHeight != current.dmPelsHeight
                 || registry.dmDisplayFrequency != current.dmDisplayFrequency))
            {
                Log.Warn($"原生分辨率快照：注册表 {registry.dmPelsWidth}×{registry.dmPelsHeight}@{registry.dmDisplayFrequency}Hz "
                         + $"与当前会话 {current.dmPelsWidth}×{current.dmPelsHeight}@{current.dmDisplayFrequency}Hz 不一致，以当前会话为准");
            }
        }
        else
        {
            dm = registry;
            source = "registry";
            Log.Warn($"原生分辨率快照：当前会话模式读不到，退回注册表持久化模式（可能不是此刻真实模式）");
        }

        if (dm.dmPelsWidth == 0 || dm.dmPelsHeight == 0) return null;

        int hz = (int)dm.dmDisplayFrequency;
        Log.Info($"抓屏设备={primary.Name} 显示器名={(primary.Adapter.Length > 0 ? primary.Adapter : "?")} "
                 + $"类型={(primary.Virtual ? "虚拟" : "物理")} {dm.dmPelsWidth}×{dm.dmPelsHeight}@{hz}Hz"
                 + $"（可支持最高 {primary.MaxHz}Hz，来源 {source}）");

        return new NativeSnapshot(
            (int)dm.dmPelsWidth,
            (int)dm.dmPelsHeight,
            hz,
            primary.Name,
            source,
            Environment.TickCount64);
    }
}
