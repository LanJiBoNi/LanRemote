using System.Runtime.InteropServices;

namespace LanRemote.Agent.SystemTools;

/// <summary>
/// 隐私遮罩：参考 UU 远程的"黑屏遮罩"思路。
///
/// 做法是在被控端的每一块屏幕上盖一层窗口，这层窗口有四个关键属性：
///   1. 置顶（TOPMOST）：盖在所有普通窗口之上，坐在那台电脑前的人只看到一片黑；
///   2. 鼠标可穿透（TRANSPARENT + LAYERED）且不抢焦点（NOACTIVATE）：远控注入的点击落到下面的真实窗口上，
///      本机的人也不会因为误点这层罩子而把焦点抢走；
///   3. 对抓屏不可见（WDA_EXCLUDEFROMCAPTURE）：物理屏幕上它是黑的，但 DXGI / GDI 抓出来的画面里
///      根本没有这层罩子，所以控制端照常看到桌面；
///   4. 显示器没有断电：不像"真关显示器"会让桌面复制停摆，这条路下抓屏和帧率完全不受影响。
///
/// 第 3 点要求 Windows 10 2004 以上；系统不支持时直接拒绝开启，绝不盖一层"把控制端也挡黑"的罩子。
/// </summary>
public static class PrivacyMask
{
    private const uint ExStyle =
        0x00000008   // WS_EX_TOPMOST
        | 0x00000020 // WS_EX_TRANSPARENT
        | 0x00000080 // WS_EX_TOOLWINDOW
        | 0x00080000 // WS_EX_LAYERED
        | 0x08000000; // WS_EX_NOACTIVATE

    private const int Style = unchecked((int)0x80000000)   // WS_POPUP
                             | 0x10000000;                  // WS_VISIBLE

    private const uint LWA_ALPHA = 0x2;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x11;

    private const int SW_HIDE = 0;
    private const int SW_SHOWNOACTIVATE = 4;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;

    private static readonly IntPtr HwndTopmost = new(-1);

    // GetStockObject 属于 gdi32，之前误写成 user32，导致类初始化直接抛 EntryPointNotFoundException。
    // 静态构造一炸，Show/Hide 每次调用都跟着炸，还会把整个远控会话带断。
    // 这里用函数包一层，取不到就退回系统画刷常量 4（BLACK_BRUSH），绝不让初始化抛异常。
    private static readonly IntPtr BlackBrush = LoadBlackBrush();

    private static IntPtr LoadBlackBrush()
    {
        try
        {
            IntPtr brush = GetStockObject(BlackBrushStockIndex);
            if (brush != IntPtr.Zero) return brush;
        }
        catch
        {
            // 下面的常量兜底
        }

        return new IntPtr(BlackBrushStockIndex);
    }

    private const int BlackBrushStockIndex = 4;   // BLACK_BRUSH

    private delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    private delegate bool MonitorEnumProc(IntPtr monitor, IntPtr hdc, ref RECT rect, IntPtr data);
    private delegate void TimerProc(IntPtr hwnd, uint msg, UIntPtr id, uint time);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASS
    {
        public uint style;
        public WndProc lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassW(ref WNDCLASS wndClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string className, string windowName,
        int style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hwnd, int command);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint color, byte alpha, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc callback, IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr monitor, ref MONITORINFO info);

    [DllImport("gdi32.dll")]
    private static extern IntPtr GetStockObject(int index);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? moduleName);

    [DllImport("user32.dll")]
    private static extern UIntPtr SetTimer(IntPtr hwnd, UIntPtr id, uint elapse, TimerProc callback);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG msg, IntPtr hwnd, uint min, uint max);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG msg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref MSG msg);

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public UIntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int x, y;
    }

    private static readonly List<IntPtr> _windows = new();

    /// <summary>窗口过程：有图时自己画，没图时交给系统用黑色画刷刷背景（就是原来的"黑屏防护"）。</summary>
    private static readonly WndProc _proc = MaskProc;

    private static IntPtr MaskProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        const uint WM_PAINT = 0x000F;
        const uint WM_ERASEBKGND = 0x0014;

        if (msg == WM_PAINT && _imageBits != null)
        {
            try
            {
                IntPtr hdc = BeginPaint(hwnd, out PAINTSTRUCT ps);
                PaintImage(hwnd, hdc, _imageBits, _imageW, _imageH);
                EndPaint(hwnd, ref ps);
                return IntPtr.Zero;
            }
            catch
            {
                // 画图失败就退回系统的黑底，绝不能把遮罩线程带崩
            }
        }
        else if (msg == WM_ERASEBKGND && _imageBits != null)
        {
            return new IntPtr(1);   // 有图时别先刷黑，避免闪一下
        }

        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private static void PaintImage(IntPtr hwnd, IntPtr hdc, byte[] bits, int w, int h)
    {
        GetClientRect(hwnd, out RECT rc);
        FillRect(hdc, ref rc, BlackBrush);   // 比例不一致时四周留黑边

        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = w,
                biHeight = -h,      // 负高度 = 自上而下，跟原始像素顺序一致
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0,  // BI_RGB
            },
        };

        IntPtr pinned = Marshal.AllocHGlobal(bits.Length);
        try
        {
            Marshal.Copy(bits, 0, pinned, bits.Length);
            int cw = Math.Max(1, rc.Right - rc.Left);
            int ch = Math.Max(1, rc.Bottom - rc.Top);
            StretchDIBits(hdc, 0, 0, cw, ch, 0, 0, w, h, pinned, ref bmi, 0, 0x00CC0020 /* SRCCOPY */);
        }
        finally
        {
            Marshal.FreeHGlobal(pinned);
        }
    }
    private static readonly MonitorEnumProc _enumProc = OnMonitor;
    private static readonly TimerProc _timerProc = OnTimer;

    private static Thread? _thread;
    private static volatile bool _on;
    private static volatile bool _ready;
    private static string? _unsupported;

    public static bool IsOn => _on;

    // 伪装图片：隐私屏保。原始 BGRA 像素，没有就用系统黑底。
    private static volatile byte[]? _imageBits;
    private static int _imageW;
    private static int _imageH;

    /// <summary>
    /// 载入伪装图片（私有 raw 格式：4 字节宽 + 4 字节高 + 自上而下 BGRA）。
    /// 之所以不直接吃 JPG/PNG：被控端不想为了画一张图去背 WIC / System.Drawing 的依赖，
    /// 解码放在控制端做最省事，反正控制端本来就有 WPF。
    /// </summary>
    public static bool SetImage(string path, out string detail)
    {
        try
        {
            byte[] raw = File.ReadAllBytes(path);
            if (raw.Length < 8)
            {
                detail = "伪装图片文件损坏（太短）";
                return false;
            }

            int w = BitConverter.ToInt32(raw, 0);
            int h = BitConverter.ToInt32(raw, 4);
            if (w <= 0 || h <= 0 || w > 8192 || h > 8192 || raw.Length < 8 + w * h * 4)
            {
                detail = $"伪装图片尺寸不合法（{w}×{h}）";
                return false;
            }

            var bits = new byte[w * h * 4];
            Array.Copy(raw, 8, bits, 0, bits.Length);

            _imageBits = bits;
            _imageW = w;
            _imageH = h;

            lock (_windows)
            {
                foreach (IntPtr hwnd in _windows) InvalidateRect(hwnd, IntPtr.Zero, true);
            }

            detail = $"伪装图片已载入（{w}×{h}）";
            return true;
        }
        catch (Exception ex)
        {
            detail = "载入伪装图片失败：" + ex.Message;
            return false;
        }
    }

    /// <summary>丢掉伪装图片，回到纯黑防护。</summary>
    public static void ClearImage()
    {
        _imageBits = null;
        _imageW = 0;
        _imageH = 0;

        try
        {
            lock (_windows)
            {
                foreach (IntPtr hwnd in _windows) InvalidateRect(hwnd, IntPtr.Zero, true);
            }
        }
        catch
        {
            // 重绘失败不影响"已经是黑的"这个事实
        }
    }

    /// <summary>盖上遮罩。系统不支持"抓屏不可见"时返回 false，并说明原因。</summary>
    public static bool Show(out string detail)
    {
        lock (typeof(PrivacyMask))
        {
            try
            {
                EnsureThread();
                if (_unsupported != null)
                {
                    detail = _unsupported;
                    return false;
                }

                int shown = 0;
                lock (_windows)
                {
                    foreach (IntPtr hwnd in _windows)
                    {
                        ShowWindow(hwnd, SW_SHOWNOACTIVATE);
                        BringToTop(hwnd);
                        shown++;
                    }
                }

                _on = shown > 0;
                detail = shown > 0 ? "已盖上隐私遮罩（物理屏幕黑屏，远控画面不受影响）" : "没有可以遮盖的屏幕";
                return _on;
            }
            catch (Exception ex)
            {
                detail = "隐私遮罩失败：" + ex.Message;
                return false;
            }
        }
    }

    public static void Hide()
    {
        _on = false;
        try
        {
            lock (_windows)
            {
                foreach (IntPtr hwnd in _windows) ShowWindow(hwnd, SW_HIDE);
            }
        }
        catch
        {
            // 撤罩失败绝不能往上抛：一抛就变成会话异常，用户看到的就是"点一下就断连"
        }
    }

    private static void BringToTop(IntPtr hwnd)
    {
        SetWindowPos(hwnd, HwndTopmost, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
    }

    private static void OnTimer(IntPtr hwnd, uint msg, UIntPtr id, uint time)
    {
        // 有些程序（播放器、游戏、置顶便签）自己也会抢置顶，每秒把罩子重新压回最上面
        if (!_on) return;
        lock (_windows)
        {
            foreach (IntPtr window in _windows) BringToTop(window);
        }
    }

    private static bool OnMonitor(IntPtr monitor, IntPtr hdc, ref RECT rect, IntPtr data)
    {
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfoW(monitor, ref info)) return true;

        RECT r = info.rcMonitor;
        IntPtr hwnd = CreateWindowExW(ExStyle, "LanRemotePrivacyMask", "", Style,
            r.Left, r.Top, Math.Max(1, r.Right - r.Left), Math.Max(1, r.Bottom - r.Top),
            IntPtr.Zero, IntPtr.Zero, GetModuleHandleW(null), IntPtr.Zero);
        if (hwnd == IntPtr.Zero) return true;

        // 罩子必须对抓屏不可见，否则控制端看到的也是一片黑
        if (!SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE))
        {
            _unsupported = "这台电脑的系统不支持隐私屏（需要 Windows 11 或 Windows 10 2004 以上）";
            DestroyWindow(hwnd);
            return true;
        }

        SetLayeredWindowAttributes(hwnd, 0, 255, LWA_ALPHA);
        lock (_windows) _windows.Add(hwnd);
        return true;
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);

    // ---- 伪装图片（隐私屏保）用的 GDI ----

    [StructLayout(LayoutKind.Sequential)]
    private struct PAINTSTRUCT
    {
        public IntPtr hdc;
        public bool fErase;
        public RECT rcPaint;
        public bool fRestore;
        public bool fIncUpdate;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] rgbReserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public int biSize;
        public int biWidth;
        public int biHeight;
        public short biPlanes;
        public short biBitCount;
        public int biCompression;
        public int biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public int biClrUsed;
        public int biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public int bmiColors;   // 32bpp BI_RGB 用不到调色板，占位即可
    }

    [DllImport("user32.dll")]
    private static extern IntPtr BeginPaint(IntPtr hwnd, out PAINTSTRUCT ps);

    [DllImport("user32.dll")]
    private static extern bool EndPaint(IntPtr hwnd, ref PAINTSTRUCT ps);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hwnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern bool InvalidateRect(IntPtr hwnd, IntPtr rect, bool erase);

    [DllImport("user32.dll")]
    private static extern int FillRect(IntPtr hdc, ref RECT rect, IntPtr brush);

    [DllImport("gdi32.dll")]
    private static extern int StretchDIBits(IntPtr hdc, int xDest, int yDest, int wDest, int hDest,
        int xSrc, int ySrc, int wSrc, int hSrc, IntPtr bits, ref BITMAPINFO bmi, uint usage, uint rop);

    private static void EnsureThread()
    {
        if (_thread is { IsAlive: true })
        {
            for (int i = 0; i < 100 && !_ready; i++) Thread.Sleep(20);
            return;
        }

        _ready = false;
        _thread = new Thread(() =>
        {
            try
            {
                IntPtr instance = GetModuleHandleW(null);
                var wc = new WNDCLASS
                {
                    style = 0x0008, // CS_OWNDC
                    lpfnWndProc = _proc,
                    hInstance = instance,
                    hbrBackground = BlackBrush,
                    lpszClassName = "LanRemotePrivacyMask",
                };
                RegisterClassW(ref wc);
                EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, _enumProc, IntPtr.Zero);

                SetTimer(IntPtr.Zero, UIntPtr.Add(UIntPtr.Zero, 7), 1000, _timerProc);

                _ready = true;
                while (GetMessageW(out MSG msg, IntPtr.Zero, 0, 0) > 0)
                {
                    TranslateMessage(ref msg);
                    DispatchMessageW(ref msg);
                }
            }
            catch
            {
                // 罩子起不来就当没有这功能，不能影响远控本身
                _ready = true;
            }
        })
        {
            IsBackground = true,
            Name = "privacy-mask",
        };
        _thread.Start();

        for (int i = 0; i < 150 && !_ready; i++) Thread.Sleep(20);
    }
}
