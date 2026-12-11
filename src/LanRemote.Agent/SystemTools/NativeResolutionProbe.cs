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
    /// 取物理主输出的原生快照；取不到（无输出 / 两种模式都读失败）返回 null，由门控降级为 NativeUnknown。
    /// </summary>
    public static NativeSnapshot? CapturePrimary()
    {
        var monitors = Monitors.Enumerate();
        var primary = monitors.FirstOrDefault(m => m.Primary) ?? monitors.FirstOrDefault();
        if (primary is null) return null;

        var registry = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
        var current = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
        bool regOk = EnumDisplaySettings(primary.Name, ENUM_REGISTRY_SETTINGS, ref registry);
        bool curOk = EnumDisplaySettings(primary.Name, ENUM_CURRENT_SETTINGS, ref current);
        if (!regOk && !curOk) return null;

        DEVMODE dm;
        string source;
        if (regOk)
        {
            dm = registry;
            source = "registry";
            if (curOk &&
                (registry.dmPelsWidth != current.dmPelsWidth || registry.dmPelsHeight != current.dmPelsHeight))
            {
                Log.Warn($"原生分辨率快照：注册表 {registry.dmPelsWidth}×{registry.dmPelsHeight} 与当前会话 "
                         + $"{current.dmPelsWidth}×{current.dmPelsHeight} 不一致，以注册表为准");
            }
        }
        else
        {
            dm = current;
            source = "current";
        }

        if (dm.dmPelsWidth == 0 || dm.dmPelsHeight == 0) return null;

        return new NativeSnapshot(
            (int)dm.dmPelsWidth,
            (int)dm.dmPelsHeight,
            (int)dm.dmDisplayFrequency,
            primary.Name,
            source,
            Environment.TickCount64);
    }
}
