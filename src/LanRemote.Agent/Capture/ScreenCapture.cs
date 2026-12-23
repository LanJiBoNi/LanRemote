using System.Runtime.InteropServices;
using LanRemote.Shared;

namespace LanRemote.Agent.Capture;

/// <summary>显示器枚举。</summary>
public static class Monitors
{
    private const uint MONITORINFOF_PRIMARY = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref RECT rect, IntPtr data);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc callback, IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFOEX info);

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
    private static extern bool EnumDisplaySettingsW(string deviceName, uint modeNum, ref DEVMODE devMode);

    private const uint ENUM_CURRENT_SETTINGS = 0xFFFFFFFF;

    /// <summary>这块屏当前的实际刷新率（EnumDisplaySettings 实测，读不到返回 0）。</summary>
    private static int CurrentRefreshHz(string deviceName)
    {
        try
        {
            var dm = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
            if (EnumDisplaySettingsW(deviceName, ENUM_CURRENT_SETTINGS, ref dm) && dm.dmDisplayFrequency is > 0 and < 1000)
            {
                return (int)dm.dmDisplayFrequency;
            }
        }
        catch
        {
            // 读不到就当 0，由调用方按"未知"处理
        }

        return 0;
    }

    public static List<MonitorInfo> Enumerate()
    {
        var result = new List<MonitorInfo>();
        MonitorEnumProc callback = (IntPtr hMonitor, IntPtr hdc, ref RECT rect, IntPtr data) =>
        {
            var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            bool ok = GetMonitorInfoW(hMonitor, ref info);
            var source = ok ? info.rcMonitor : rect;

            // DPI/缩放只读：GetDpiForMonitor + GetScaleFactorForMonitor（注册表作佐证），
            // 只用来上报给控制端显示，绝不回头去改它。
            var dpiRead = ok
                ? LanRemote.Agent.SystemTools.DpiReading.ReadOne(hMonitor, info.szDevice)
                : default(LanRemote.Agent.SystemTools.DpiReading.Reading);

            // 身份：这块 \\.\DISPLAYn 到底是物理面板还是虚拟屏驱动
            var identity = ok ? DisplayDevices.Find(info.szDevice) : null;

            result.Add(new MonitorInfo
            {
                X = source.Left,
                Y = source.Top,
                Width = source.Right - source.Left,
                Height = source.Bottom - source.Top,
                Primary = ok && (info.dwFlags & MONITORINFOF_PRIMARY) != 0,
                Hz = ok ? CurrentRefreshHz(info.szDevice) : 0,
                ScalePercent = dpiRead.Percent,
                Dpi = dpiRead.Dpi,
                Name = ok ? info.szDevice : $"DISPLAY{result.Count + 1}",
                Virtual = identity?.Virtual ?? false,
                MaxHz = identity?.MaxHz ?? 0,
                Adapter = identity?.Adapter ?? string.Empty,
            });
            return true;
        };

        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero);
        GC.KeepAlive(callback);

        if (result.Count == 0)
        {
            // 极端兜底：取系统度量
            result.Add(new MonitorInfo
            {
                X = 0,
                Y = 0,
                Width = 1920,
                Height = 1080,
                Primary = true,
                Name = "PRIMARY",
            });
        }

        // 物理优先：用户机上常年挂着 MTT / OrayIdd / GameViewer / MuMu 等虚拟屏，
        // 它们经常被设成"主屏 + 2560×1600@60"，按 Primary 排序就会把虚拟屏排在第一位、
        // 被默认抓走（2026-12-16 现场：抓的是虚拟屏，物理 240Hz 面板一帧没采到）。
        // 所以先按 物理/虚拟 分组，再在组内按 Primary 排：索引 0 永远是能代表用户眼前画面的那块。
        result = result
            .OrderBy(m => m.Virtual)
            .ThenByDescending(m => m.Primary)
            .ToList();
        return result;
    }
}

/// <summary>屏幕抓取接口，便于后续替换为 DXGI Desktop Duplication。</summary>
public interface IScreenCapture : IDisposable
{
    int Width { get; }

    int Height { get; }

    int Stride { get; }

    /// <summary>抓取一帧到内部缓冲，返回其视图（BGRA32，top-down）。</summary>
    ReadOnlySpan<byte> Capture();

    /// <summary>抓取到的数据指针（供编码器零拷贝写入管道）。</summary>
    IntPtr Bits { get; }
}

/// <summary>
/// GDI 抓屏：CreateDIBSection + BitBlt 直接写入 DIB 内存，避免 GetDIBits 的额外拷贝。
/// 桌面 DC（GetDC(NULL)）的坐标系就是虚拟屏幕坐标，源坐标直接用显示器矩形即可。
/// </summary>
public sealed unsafe class GdiCaptureSource : IScreenCapture
{
    private const uint SRCCOPY = 0x00CC0020;

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
    }

    private IntPtr _screenDc;
    private readonly IntPtr _memDc;
    private readonly IntPtr _bitmap;
    private readonly IntPtr _oldBitmap;
    private readonly IntPtr _bits;
    private readonly int _srcX;
    private readonly int _srcY;
    private long _dcVersion;
    private string _dcDesktop = "";
    private int _blackFrames;
    private long _lastBlackLog;
    private long _lastBltLog;
    private bool _disposed;

    public GdiCaptureSource(MonitorInfo monitor)
    {
        if (monitor == null) throw new ArgumentNullException(nameof(monitor));

        // H.264 yuv420p 需要偶数宽高，这里统一向下取偶
        Width = Math.Max(2, monitor.Width & ~1);
        Height = Math.Max(2, monitor.Height & ~1);
        Stride = Width * 4;
        _srcX = monitor.X;
        _srcY = monitor.Y;

        // 关键顺序：GetDC(NULL) 拿到的是"调用线程当前所在桌面"的 DC。
        // 必须先把线程绑到输入桌面（UAC 时是 Winlogon），再取 DC；
        // 反过来的话拿到的是已经不可见的 Default 桌面 DC，BitBlt 出来就是纯黑，
        // 而且版本号刚记成新值，RefreshDesktopDc 再也不会重取——黑屏会一直卡住。
        Desktop.SecureDesktop.Ensure();

        _screenDc = GetDC(IntPtr.Zero);
        if (_screenDc == IntPtr.Zero) throw new InvalidOperationException("无法获取桌面 DC");
        _dcVersion = Desktop.SecureDesktop.Version;
        _dcDesktop = Desktop.SecureDesktop.ThreadName();

        string target = Desktop.SecureDesktop.CurrentName;
        if (string.Equals(_dcDesktop, target, StringComparison.OrdinalIgnoreCase))
        {
            Log.Info($"GDI 抓屏初始化：线程桌面「{_dcDesktop}」，输入桌面「{target}」");
        }
        else
        {
            Log.Warn($"GDI 抓屏初始化：线程桌面「{_dcDesktop}」，但输入桌面是「{target}」——没绑过去，画面会是黑的");
        }

        _memDc = CreateCompatibleDC(_screenDc);

        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = Width,
                biHeight = -Height, // 负数 = top-down，与 H.264/写位图方向一致
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0, // BI_RGB
            },
        };

        _bitmap = CreateDIBSection(_screenDc, ref bmi, 0, out _bits, IntPtr.Zero, 0);
        if (_bitmap == IntPtr.Zero || _bits == IntPtr.Zero)
        {
            throw new InvalidOperationException("CreateDIBSection 失败");
        }

        _oldBitmap = SelectObject(_memDc, _bitmap);
    }

    public int Width { get; }

    public int Height { get; }

    public int Stride { get; }

    public IntPtr Bits => _bits;

    public ReadOnlySpan<byte> Capture()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(GdiCaptureSource));

        // 安全桌面上 DXGI 会被系统拒绝（Desktop duplication access denied），
        // 唯一能抓到 UAC 窗口的就是这条 GDI 通路：线程先绑到 Winlogon，再 BitBlt。
        // 桌面是线程属性：UAC/锁屏时前台切到 Winlogon，本线程必须先跟过去，
        // 否则 BitBlt 抓到的还是原来那块桌面的残影（表现就是画面定死不动）。
        Desktop.SecureDesktop.Ensure();
        RefreshDesktopDc();

        long t0 = Environment.TickCount64;
        bool ok = BitBlt(_memDc, 0, 0, Width, Height, _screenDc, _srcX, _srcY, SRCCOPY);
        long cost = Environment.TickCount64 - t0;
        if (!ok)
        {
            // BitBlt 偶发失败（例如锁屏切换、显示模式改变），返回上一帧内容
            int err = Marshal.GetLastWin32Error();
            long now = Environment.TickCount64;
            if (now - _lastBltLog >= 3000)
            {
                _lastBltLog = now;
                Log.Warn($"BitBlt 失败（耗时 {cost}ms，错误 {err}，线程桌面「{Desktop.SecureDesktop.ThreadName()}」，输入桌面「{Desktop.SecureDesktop.CurrentName}」），沿用上一帧");
            }
        }
        else
        {
            if (cost >= 300)
            {
                long now = Environment.TickCount64;
                if (now - _lastBltLog >= 3000)
                {
                    _lastBltLog = now;
                    Log.Warn($"BitBlt 异常缓慢：{cost}ms（线程桌面「{Desktop.SecureDesktop.ThreadName()}」）");
                }
            }

            CheckBlackFrame();
        }

        return new ReadOnlySpan<byte>((void*)_bits, Stride * Height);
    }

    /// <summary>
    /// 全黑自愈：DC 属于旧桌面时 BitBlt 会成功但整帧都是 0，光看返回值发现不了。
    /// 连续多帧全黑且当前在安全桌面上，就作废缓存的 DC 状态，让下一帧重取。
    /// </summary>
    private void CheckBlackFrame()
    {
        bool black = true;
        byte* p = (byte*)_bits;
        int total = Stride * Height;
        for (int i = 0; i + 4 <= total; i += 4096)
        {
            if (*(uint*)(p + i) != 0) { black = false; break; }
        }

        if (!black)
        {
            _blackFrames = 0;
            return;
        }

        _blackFrames++;
        if (_blackFrames < 15) return;

        long now = Environment.TickCount64;
        if (now - _lastBlackLog < 10000) return;
        _lastBlackLog = now;

        string here = Desktop.SecureDesktop.ThreadName();
        Log.Warn($"GDI 抓屏连续 {_blackFrames} 帧全黑（线程桌面「{here}」，输入桌面「{Desktop.SecureDesktop.CurrentName}」），重取屏幕 DC");

        // 作废缓存：下一帧 RefreshDesktopDc 会重新 GetDC(NULL)
        _dcVersion = -1;
        _dcDesktop = "";
        _blackFrames = 0;
    }

    /// <summary>
    /// 桌面切换后必须重新取一次屏幕 DC：GetDC(NULL) 拿到的是"调用线程当前桌面"的 DC，
    /// 沿用旧 DC 会一直抓到已经不可见的那块桌面（表现就是纯黑或画面定死）。
    /// 判断不能只看版本号——版本号是看护线程的视角，线程实际在哪块桌面要看 GetThreadDesktop，
    /// 两者错位时（例如看护已记录切换、本线程还没绑过去）同样要重取。
    /// </summary>
    private void RefreshDesktopDc()
    {
        string here = Desktop.SecureDesktop.ThreadName();
        long version = Desktop.SecureDesktop.Version;
        if (version == _dcVersion && string.Equals(here, _dcDesktop, StringComparison.OrdinalIgnoreCase)) return;

        IntPtr fresh = GetDC(IntPtr.Zero);
        if (fresh == IntPtr.Zero) return; // 切换瞬间可能取不到，保持旧状态，下一帧再试

        IntPtr old = _screenDc;
        _screenDc = fresh;
        _dcVersion = version;
        _dcDesktop = here;
        if (old != IntPtr.Zero) ReleaseDC(IntPtr.Zero, old);

        string target = Desktop.SecureDesktop.CurrentName;
        if (string.Equals(here, target, StringComparison.OrdinalIgnoreCase))
        {
            Log.Info($"GDI 抓屏已切到桌面「{here}」");
        }
        else
        {
            Log.Warn($"GDI 抓屏取到的是「{here}」的 DC，但当前输入桌面是「{target}」——本线程没能绑过去，画面会是黑的");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_oldBitmap != IntPtr.Zero) SelectObject(_memDc, _oldBitmap);
        if (_bitmap != IntPtr.Zero) DeleteObject(_bitmap);
        if (_memDc != IntPtr.Zero) DeleteDC(_memDc);
        if (_screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, _screenDc);
    }
}