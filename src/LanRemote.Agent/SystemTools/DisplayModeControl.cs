using System.Runtime.InteropServices;

namespace LanRemote.Agent.SystemTools;

/// <summary>
/// 真·改分辨率：ChangeDisplaySettingsEx。
/// 这是"改被控端显示器模式"，不是编码侧缩放 —— 被控端上的应用会真的重新布局，
/// 抓屏尺寸跟着变，鼠标坐标天然 1:1。
/// 连接前的模式会存下来，断开/退出时还原。
/// </summary>
public static class DisplayModeControl
{
    private const int ENUM_CURRENT_SETTINGS = -1;
    private const int DM_PELSWIDTH = 0x00080000;
    private const int DM_PELSHEIGHT = 0x00100000;
    private const int DM_DISPLAYFREQUENCY = 0x00400000;
    private const uint CDS_UPDATEREGISTRY = 0x00000001;
    private const uint CDS_TEST = 0x00000002;
    private const int DISP_CHANGE_SUCCESSFUL = 0;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public short dmSpecVersion;
        public short dmDriverVersion;
        public short dmSize;
        public short dmDriverExtra;
        public int dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public int dmDisplayOrientation;
        public int dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel;
        public int dmPelsWidth;
        public int dmPelsHeight;
        public int dmDisplayFlags;
        public int dmDisplayFrequency;
        public int dmICMMethod;
        public int dmICMIntent;
        public int dmMediaType;
        public int dmDitherType;
        public int dmReserved1;
        public int dmReserved2;
        public int dmPanningWidth;
        public int dmPanningHeight;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsW(string deviceName, int modeNum, ref DEVMODE devMode);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsExW(string deviceName, ref DEVMODE devMode, IntPtr hwnd, uint flags, IntPtr param);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevicesW(string device, uint devNum, ref DISPLAY_DEVICE displayDevice);

    private static readonly object Gate = new();
    private static DEVMODE? _saved;
    private static string? _savedDevice;

    /// <summary>当前这块屏的分辨率，取系统真值（不信缓存）。</summary>
    public static (int W, int H) Current(string deviceName)
    {
        var dm = NewDevMode();
        if (!EnumDisplaySettingsW(deviceName, ENUM_CURRENT_SETTINGS, ref dm)) return (0, 0);
        return (dm.dmPelsWidth, dm.dmPelsHeight);
    }

    /// <summary>这种分辨率这块屏到底支不支持（驱动模式表里有没有）。</summary>
    public static bool Supports(string deviceName, int w, int h)
    {
        for (int i = 0; i < 512; i++)
        {
            var dm = NewDevMode();
            if (!EnumDisplaySettingsW(deviceName, i, ref dm)) break;
            if (dm.dmPelsWidth == w && dm.dmPelsHeight == h) return true;
        }
        return false;
    }

    /// <summary>驱动报出来的可用分辨率（去重、按宽高排序），给控制端下拉用。</summary>
    public static List<(int W, int H)> Modes(string deviceName)
    {
        var set = new SortedSet<(int W, int H)>();
        for (int i = 0; i < 512; i++)
        {
            var dm = NewDevMode();
            if (!EnumDisplaySettingsW(deviceName, i, ref dm)) break;
            if (dm.dmBitsPerPel < 32) continue;
            set.Add((dm.dmPelsWidth, dm.dmPelsHeight));
        }
        return set.ToList();
    }

    /// <summary>
    /// 把显示器切成 w×h。返回 (成功, 说明)。
    /// 第一次切之前把当前模式存起来，之后 Restore 用。
    /// </summary>
    public static (bool Ok, string Detail) Apply(string deviceName, int width, int height)
    {
        if (width <= 0 || height <= 0) return Restore(deviceName);

        lock (Gate)
        {
            var cur = NewDevMode();
            if (!EnumDisplaySettingsW(deviceName, ENUM_CURRENT_SETTINGS, ref cur))
                return (false, $"读不到 {deviceName} 的当前显示模式");

            if (_saved == null || _savedDevice != deviceName)
            {
                _saved = cur;
                _savedDevice = deviceName;
            }

            if (cur.dmPelsWidth == width && cur.dmPelsHeight == height)
                return (true, $"已经是 {width}×{height}");

            if (!Supports(deviceName, width, height))
            {
                var few = string.Join("、", Modes(deviceName).TakeLast(6).Select(m => $"{m.W}×{m.H}"));
                return (false, $"这块屏不支持 {width}×{height}（支持的有：{few}）");
            }

            // 挑一个同分辨率的模式，优先 60Hz，拿不到就沿用当前刷新率
            var target = NewDevMode();
            target.dmDeviceName = deviceName;
            target.dmSize = (short)Marshal.SizeOf<DEVMODE>();
            target.dmPelsWidth = width;
            target.dmPelsHeight = height;
            target.dmFields = DM_PELSWIDTH | DM_PELSHEIGHT;

            int bestRate = 0;
            for (int i = 0; i < 512; i++)
            {
                var dm = NewDevMode();
                if (!EnumDisplaySettingsW(deviceName, i, ref dm)) break;
                if (dm.dmPelsWidth != width || dm.dmPelsHeight != height) continue;
                if (dm.dmBitsPerPel != 32) continue;
                int rate = dm.dmDisplayFrequency;
                if (rate <= 1) continue;
                if (bestRate == 0 || Math.Abs(rate - 60) < Math.Abs(bestRate - 60)) bestRate = rate;
            }

            if (bestRate > 0)
            {
                target.dmDisplayFrequency = bestRate;
                target.dmFields |= DM_DISPLAYFREQUENCY;
            }

            int rc = ChangeDisplaySettingsExW(deviceName, ref target, IntPtr.Zero, CDS_UPDATEREGISTRY, IntPtr.Zero);
            if (rc != DISP_CHANGE_SUCCESSFUL)
            {
                return (false, rc switch
                {
                    1 => "改分辨率被拒绝，需要重启（DISP_CHANGE_RESTART）",
                    -1 => "显示驱动报 DISP_CHANGE_FAILED",
                    -2 => "这种分辨率这块屏不支持（DISP_CHANGE_BADMODE）",
                    _ => $"改分辨率失败，代码 {rc}",
                });
            }

            var now = Current(deviceName);
            return now.W == width && now.H == height
                ? (true, $"{now.W}×{now.H} {(bestRate > 0 ? bestRate + "Hz" : string.Empty)}".Trim())
                : (false, $"系统只切到了 {now.W}×{now.H}");
        }
    }

    /// <summary>还原成连接前的模式。没改过就什么也不做。</summary>
    public static (bool Ok, string Detail) Restore(string deviceName)
    {
        lock (Gate)
        {
            if (_saved == null) return (true, "没改过分辨率");

            var dm = _saved.Value;
            dm.dmDeviceName = deviceName;
            dm.dmSize = (short)Marshal.SizeOf<DEVMODE>();

            int rc = ChangeDisplaySettingsExW(deviceName, ref dm, IntPtr.Zero, CDS_UPDATEREGISTRY, IntPtr.Zero);
            _saved = null;
            _savedDevice = null;

            if (rc != DISP_CHANGE_SUCCESSFUL) return (false, $"还原分辨率失败，代码 {rc}");
            var now = Current(deviceName);
            return (true, $"已还原 {now.W}×{now.H}");
        }
    }

    /// <summary>进程退出时兜底还原（文件级静态，不依赖会话实例）。</summary>
    public static bool HasPendingChange => _saved != null;

    private static DEVMODE NewDevMode()
    {
        return new DEVMODE
        {
            dmDeviceName = string.Empty,
            dmFormName = string.Empty,
            dmSize = (short)Marshal.SizeOf<DEVMODE>(),
        };
    }
}