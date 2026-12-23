// 游戏视角模拟器（验收靶子）
//
// 目的：用「游戏读鼠标的那套 API」去读数，判断远控注入的位移到底有没有进设备栈。
//   - Raw Input（UE4 / 鸣潮这类游戏用的就是它，RegisterRawInputDevices + WM_INPUT）
//   - 同时统计窗口消息（WM_MOUSEMOVE），用来对照"老的消息层注入为什么在游戏里无效"
//
// 用法：
//   RawInputTarget.exe                 全屏跑 20 秒，结束打印判定
//   RawInputTarget.exe --seconds 30    跑 30 秒
//   RawInputTarget.exe --windowed      小窗口跑（不抢全屏，方便边看边操作）
//   RawInputTarget.exe --quiet         不显示窗口内容（仍然注册 INPUTSINK 收数据）
//
// 判定口径：
//   设备层 0 事件            → 注入完全没进 HID 栈
//   只有绝对移动、没有相对   → UE4 类游戏的视角不会动
//   有相对位移事件           → 游戏能读到，链路通

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace RawInputTarget;

internal static class Program
{
    private const int WM_INPUT = 0x00FF;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_MBUTTONDOWN = 0x0207;
    private const int WM_SETCURSOR = 0x0020;
    private const int WM_PAINT = 0x000F;
    private const int WM_DESTROY = 0x0002;

    private const uint RID_INPUT = 0x10000003;
    private const uint RIDEV_INPUTSINK = 0x00000100;

    private const ushort HID_USAGE_PAGE_GENERIC = 0x01;
    private const ushort HID_USAGE_GENERIC_MOUSE = 0x02;
    private const ushort HID_USAGE_GENERIC_KEYBOARD = 0x06;

    // RAWMOUSE.usFlags
    private const ushort MOUSE_MOVE_RELATIVE = 0x00;
    private const ushort MOUSE_MOVE_ABSOLUTE = 0x01;
    private const ushort MOUSE_VIRTUAL_DESKTOP = 0x02;

    // RAWMOUSE.usButtonFlags
    private const ushort RI_MOUSE_LEFT_BUTTON_DOWN = 0x0001;
    private const ushort RI_MOUSE_LEFT_BUTTON_UP = 0x0002;
    private const ushort RI_MOUSE_RIGHT_BUTTON_DOWN = 0x0004;
    private const ushort RI_MOUSE_RIGHT_BUTTON_UP = 0x0008;
    private const ushort RI_MOUSE_MIDDLE_BUTTON_DOWN = 0x0010;
    private const ushort RI_MOUSE_MIDDLE_BUTTON_UP = 0x0020;
    private const ushort RI_MOUSE_WHEEL = 0x0400;
    private const ushort RI_MOUSE_HWHEEL = 0x0800;

    private sealed class DeviceStat
    {
        public ulong Handle;
        public int RelEvents;
        public int AbsEvents;
        public long SumDx;
        public long SumDy;
        public int Buttons;
        public int Wheel;
        public long FirstDx, FirstDy;
    }

    private static IntPtr _hwnd;
    private static readonly WndProcDelegate WndProcRef = WndProc;
    private static readonly Dictionary<ulong, DeviceStat> MouseDevices = new();
    private static readonly HashSet<ulong> KeyboardDevices = new();

    private static int _rawMouseEvents;
    private static int _relEvents;
    private static int _absEvents;
    private static int _relFromDevice;      // 相对位移里，来自「有设备身份」的事件数（hDevice != 0）
    private static int _relFromAnonymous;   // 相对位移里，hDevice == 0 的事件数（注入痕迹）
    private static long _sumDx, _sumDy;
    private static int _maxDx, _maxDy;
    private static int _buttonEvents;
    private static int _wheelEvents;
    private static int _rawKeyEvents;
    private static int _msgMouseMove;
    private static int _msgButtonDown;

    private static int _width, _height;
    private static bool _showWindow = true;
    private static IntPtr _font;

    private static int Main(string[] args)
    {
        // 输出统一 UTF8：启动器按 UTF8 重定向读日志，避免中文 Windows 代码页导致判定文案乱码。
        Console.OutputEncoding = Encoding.UTF8;
        try
        {
            return Run(args);
        }
        catch (Exception ex)
        {
            Console.WriteLine("[靶子] 崩溃：" + ex);
            return 9;
        }
    }

    private static int Run(string[] args)
    {
        int seconds = 20;
        bool windowed = false;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--seconds" when i + 1 < args.Length:
                    int.TryParse(args[i + 1], out seconds);
                    i++;
                    break;
                case "--windowed":
                    windowed = true;
                    break;
                case "--quiet":
                    _showWindow = false;
                    break;
            }
        }

        if (seconds <= 0) seconds = 20;

        try { SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch { /* 老系统忽略 */ }

        _width = windowed ? 900 : GetSystemMetrics(0);
        _height = windowed ? 560 : GetSystemMetrics(1);

        if (!CreateWindowAndRegister())
        {
            Console.WriteLine("窗口创建失败，err=" + Marshal.GetLastWin32Error());
            return 1;
        }

        Console.WriteLine($"[靶子] 开始采样 {seconds} 秒（Raw Input INPUTSINK 已注册）…");
        var sw = Stopwatch.StartNew();
        long lastReport = 0;

        while (sw.Elapsed.TotalSeconds < seconds)
        {
            while (PeekMessage(out MSG msg, IntPtr.Zero, 0, 0, 1))
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }

            if (_showWindow) Render();

            if (sw.ElapsedMilliseconds - lastReport >= 2000)
            {
                lastReport = sw.ElapsedMilliseconds;
                Console.WriteLine($"[{sw.Elapsed.TotalSeconds,5:F1}s] 设备层移动={_rawMouseEvents} 相对={_relEvents} 绝对={_absEvents} " +
                                  $"dx={_sumDx} dy={_sumDy} 按键={_buttonEvents} 消息层移动={_msgMouseMove}");
            }

            Thread.Sleep(5);
        }

        if (_font != IntPtr.Zero) DeleteObject(_font);
        DestroyWindow(_hwnd);
        PrintSummary();
        return 0;
    }

    private static bool CreateWindowAndRegister()
    {
        IntPtr hInst = GetModuleHandle(null);
        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            style = 0x0020 | 0x0002,          // CS_OWNDC | CS_HREDRAW
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(WndProcRef),
            hInstance = hInst,
            hCursor = IntPtr.Zero,
            lpszClassName = "LanRemoteRawInputTarget",
        };
        if (RegisterClassEx(ref wc) == 0) return false;

        _hwnd = CreateWindowEx(
            0x00000008,                        // WS_EX_TOPMOST
            wc.lpszClassName, "LanRemote Raw Input Target",
            0x80000000,                        // WS_POPUP
            _width == GetSystemMetrics(0) ? 0 : 80,
            _width == GetSystemMetrics(0) ? 0 : 80,
            _width, _height,
            IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);
        if (_hwnd == IntPtr.Zero) return false;

        ShowWindow(_hwnd, 1);
        UpdateWindow(_hwnd);

        var rid = new[]
        {
            new RAWINPUTDEVICE
            {
                usUsagePage = HID_USAGE_PAGE_GENERIC,
                usUsage = HID_USAGE_GENERIC_MOUSE,
                dwFlags = RIDEV_INPUTSINK,
                hwndTarget = _hwnd,
            },
            new RAWINPUTDEVICE
            {
                usUsagePage = HID_USAGE_PAGE_GENERIC,
                usUsage = HID_USAGE_GENERIC_KEYBOARD,
                dwFlags = RIDEV_INPUTSINK,
                hwndTarget = _hwnd,
            },
        };
        if (!RegisterRawInputDevices(rid, (uint)rid.Length, (uint)Marshal.SizeOf<RAWINPUTDEVICE>()))
        {
            Console.WriteLine("RegisterRawInputDevices 失败，err=" + Marshal.GetLastWin32Error());
            return false;
        }

        _font = CreateFont(-20, 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 0, 0, "Consolas");
        return true;
    }

    private static IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_INPUT:
                HandleRawInput(lParam);
                return IntPtr.Zero;

            case WM_MOUSEMOVE:
                _msgMouseMove++;
                return IntPtr.Zero;

            case WM_LBUTTONDOWN:
            case WM_RBUTTONDOWN:
            case WM_MBUTTONDOWN:
                _msgButtonDown++;
                return IntPtr.Zero;

            case WM_SETCURSOR:
                SetCursor(IntPtr.Zero);
                return new IntPtr(1);

            case WM_PAINT:
            {
                IntPtr dc = BeginPaint(hWnd, out PAINTSTRUCT ps);
                EndPaint(hWnd, ref ps);
                return IntPtr.Zero;
            }

            case WM_DESTROY:
                PostQuitMessage(0);
                return IntPtr.Zero;
        }

        return DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private static void HandleRawInput(IntPtr lParam)
    {
        uint size = 0;
        uint header = (uint)Marshal.SizeOf<RAWINPUTHEADER>();
        GetRawInputData(lParam, RID_INPUT, IntPtr.Zero, ref size, header);
        if (size == 0) return;

        IntPtr buf = Marshal.AllocHGlobal((int)size);
        try
        {
            if (GetRawInputData(lParam, RID_INPUT, buf, ref size, header) != size) return;

            var headerStruct = Marshal.PtrToStructure<RAWINPUTHEADER>(buf);
            IntPtr data = IntPtr.Add(buf, (int)header);
            ulong dev = (ulong)headerStruct.hDevice.ToInt64();

            if (headerStruct.dwType == 0)      // RIM_TYPEMOUSE
            {
                var mouse = Marshal.PtrToStructure<RAWMOUSE>(data);
                _rawMouseEvents++;

                if (!MouseDevices.TryGetValue(dev, out var st))
                {
                    st = new DeviceStat { Handle = dev };
                    MouseDevices[dev] = st;
                }

                bool absolute = (mouse.usFlags & MOUSE_MOVE_ABSOLUTE) != 0;
                if (absolute)
                {
                    _absEvents++;
                    st.AbsEvents++;
                }
                else
                {
                    _relEvents++;
                    st.RelEvents++;
                    if (dev != 0) _relFromDevice++; else _relFromAnonymous++;
                    _sumDx += mouse.lLastX;
                    _sumDy += mouse.lLastY;
                    st.SumDx += mouse.lLastX;
                    st.SumDy += mouse.lLastY;
                    if (Math.Abs(mouse.lLastX) > _maxDx) _maxDx = Math.Abs(mouse.lLastX);
                    if (Math.Abs(mouse.lLastY) > _maxDy) _maxDy = Math.Abs(mouse.lLastY);
                    if (st.RelEvents == 1)
                    {
                        st.FirstDx = mouse.lLastX;
                        st.FirstDy = mouse.lLastY;
                    }
                }

                ushort flags = mouse.usButtonFlags;
                if ((flags & (RI_MOUSE_LEFT_BUTTON_DOWN | RI_MOUSE_RIGHT_BUTTON_DOWN | RI_MOUSE_MIDDLE_BUTTON_DOWN)) != 0)
                {
                    _buttonEvents++;
                    st.Buttons++;
                }
                if ((flags & (RI_MOUSE_WHEEL | RI_MOUSE_HWHEEL)) != 0)
                {
                    _wheelEvents++;
                    st.Wheel++;
                }
            }
            else if (headerStruct.dwType == 1) // RIM_TYPEKEYBOARD
            {
                _rawKeyEvents++;
                KeyboardDevices.Add(dev);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private static void Render()
    {
        IntPtr dc = GetDC(_hwnd);
        if (dc == IntPtr.Zero) return;
        try
        {
            var rc = new RECT { left = 0, top = 0, right = _width, bottom = _height };
            IntPtr black = CreateSolidBrush(0x000000);
            FillRect(dc, ref rc, black);
            DeleteObject(black);

            SetBkMode(dc, 1);
            IntPtr old = SelectObject(dc, _font);

            int y = 40;
            void Line(string text, int color)
            {
                SetTextColor(dc, color);
                TextOut(dc, 40, y, text, text.Length);
                y += 34;
            }

            Line("LanRemote · 虚拟 HID 验收靶子（Raw Input）", 0x00FFFFFF);
            y += 10;
            Line($"设备层鼠标事件 {_rawMouseEvents}    相对 {_relEvents}    绝对 {_absEvents}", 0x0090D0FF);
            Line($"相对位移累计 dx={_sumDx}  dy={_sumDy}    单次最大 |dx|={_maxDx} |dy|={_maxDy}", 0x0090D0FF);
            Line($"带设备身份 {_relFromDevice}    hDevice=0（注入痕迹）{_relFromAnonymous}", _relFromAnonymous > 0 ? 0x0000A5FF : 0x0090D0FF);
            Line($"按键事件 {_buttonEvents}    滚轮事件 {_wheelEvents}    键盘事件 {_rawKeyEvents}", 0x0090D0FF);
            y += 10;
            Line($"消息层 WM_MOUSEMOVE {_msgMouseMove}    消息层按键 {_msgButtonDown}", 0x00B0B0B0);
            y += 10;

            foreach (var d in MouseDevices.Values.Take(6))
            {
                string kind = d.RelEvents > 0 ? "相对" : d.AbsEvents > 0 ? "绝对" : "无位移";
                Line($"设备 hDevice=0x{d.Handle:X}  {kind}  事件={d.RelEvents}  绝对={d.AbsEvents}  dx={d.SumDx} dy={d.SumDy}", 0x0080FF80);
            }
            if (MouseDevices.Count == 0)
                Line("尚未收到任何设备层鼠标事件", 0x006060FF);

            SelectObject(dc, old);
        }
        finally
        {
            ReleaseDC(_hwnd, dc);
        }
    }

    private static void PrintSummary()
    {
        Console.WriteLine();
        Console.WriteLine("=== 靶子读数 ===");
        Console.WriteLine($"设备层鼠标事件 : {_rawMouseEvents}");
        Console.WriteLine($"  相对位移事件 : {_relEvents}");
        Console.WriteLine($"    其中带设备身份（hDevice≠0）: {_relFromDevice}");
        Console.WriteLine($"    其中 hDevice=0（注入痕迹）  : {_relFromAnonymous}");
        Console.WriteLine($"  绝对移动事件 : {_absEvents}" + (_absEvents > 0 ? "   ← 注入方发的是绝对坐标" : ""));
        Console.WriteLine($"  位移累计     : dx={_sumDx}  dy={_sumDy}  单次最大 |dx|={_maxDx} |dy|={_maxDy}");
        Console.WriteLine($"  按键 / 滚轮  : {_buttonEvents} / {_wheelEvents}");
        Console.WriteLine($"键盘设备层事件 : {_rawKeyEvents}（设备数 {KeyboardDevices.Count}）");
        Console.WriteLine($"窗口消息       : WM_MOUSEMOVE={_msgMouseMove}  按键={_msgButtonDown}（这条只代表消息层，游戏不看它）");

        Console.WriteLine();
        Console.WriteLine("设备明细：");
        if (MouseDevices.Count == 0)
        {
            Console.WriteLine("  （无）");
        }
        else
        {
            foreach (var d in MouseDevices.Values)
            {
                Console.WriteLine($"  hDevice=0x{d.Handle:X}  相对事件={d.RelEvents}  绝对事件={d.AbsEvents}  " +
                                  $"dx={d.SumDx} dy={d.SumDy}  按键={d.Buttons} 滚轮={d.Wheel}");
            }
        }

        Console.WriteLine();
        Console.WriteLine("=== 判定 ===");
        if (_rawMouseEvents == 0)
        {
            Console.WriteLine("❌ 设备层零事件：注入完全没有进 HID 栈。");
            Console.WriteLine("   如果这是走 mouse_event / SendInput 的老后端，属于预期结果——它们只产生消息层事件。");
            Console.WriteLine("   如果这是虚拟 HID 后端，说明驱动没加载、设备没起来、或报文被驱动丢了（查 IOCTL_STATS 的 Dropped/Merged）。");
        }
        else if (_relFromDevice == 0 && _relEvents > 0)
        {
            Console.WriteLine($"❌ 有 {_relEvents} 次相对位移，但设备句柄全是 0（hDevice=0x0）。");
            Console.WriteLine("   这是 mouse_event / SendInput / InjectSyntheticPointerInput 的典型结果：事件进了 Raw Input，");
            Console.WriteLine("   但没有设备身份，还带 injected 标记。游戏按设备句柄和标记过滤 → 视角不动。");
            Console.WriteLine("   这不是反作弊吞了输入，而是注入源根本不是设备。要修只能换成真设备（虚拟 HID）。");
        }
        else if (_relFromDevice == 0 && _absEvents > 0)
        {
            Console.WriteLine("⚠ 只有绝对移动：UE4 这类读相对位移的游戏，视角不会转。");
            Console.WriteLine("   需要发相对鼠标报文（Report ID 2），或确认游戏是否接受绝对定位。");
        }
        else if (_relFromDevice > 0)
        {
            Console.WriteLine($"✅ 收到带设备身份的相对位移事件（{_relFromDevice} 次，累计 dx={_sumDx} dy={_sumDy}）。");
            Console.WriteLine("   设备层这条路是通的：游戏读 Raw Input 就能拿到位移。");
            if (_absEvents > 0)
                Console.WriteLine($"   注意：另有 {_absEvents} 次绝对移动事件混进来，确认没有后端混用。");
        }
    }

    // ---------------- Win32 ----------------

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTDEVICE
    {
        public ushort usUsagePage;
        public ushort usUsage;
        public uint dwFlags;
        public IntPtr hwndTarget;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTHEADER
    {
        public uint dwType;
        public uint dwSize;
        public IntPtr hDevice;
        public IntPtr wParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWMOUSE
    {
        public ushort usFlags;
        public ushort usButtonFlags;
        public ushort usButtonData;
        public uint ulRawButtons;
        public int lLastX;
        public int lLastY;
        public uint ulExtraInformation;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int left, top, right, bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PAINTSTRUCT
    {
        public IntPtr hdc;
        public int fErase;
        public RECT rcPaint;
        public int fRestore;
        public int fIncUpdate;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] rgbReserved;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(int exStyle, string className, string windowName,
        uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);

    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int cmd);
    [DllImport("user32.dll")] private static extern bool UpdateWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProc(IntPtr hWnd, uint msg, IntPtr wp, IntPtr lp);
    [DllImport("user32.dll")] private static extern IntPtr SetCursor(IntPtr hCursor);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern bool PostQuitMessage(int code);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] devices, uint count, uint size);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetRawInputData(IntPtr hRawInput, uint command, IntPtr data, ref uint size, uint headerSize);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool PeekMessage(out MSG msg, IntPtr hWnd, uint min, uint max, uint remove);

    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern IntPtr BeginPaint(IntPtr hWnd, out PAINTSTRUCT ps);
    [DllImport("user32.dll")] private static extern bool EndPaint(IntPtr hWnd, ref PAINTSTRUCT ps);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern int SetBkMode(IntPtr hdc, int mode);
    [DllImport("gdi32.dll")] private static extern int SetTextColor(IntPtr hdc, int color);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern bool TextOut(IntPtr hdc, int x, int y, string text, int len);

    [DllImport("gdi32.dll")] private static extern IntPtr CreateSolidBrush(int color);
    [DllImport("user32.dll")] private static extern int FillRect(IntPtr hdc, ref RECT rc, IntPtr brush);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFont(int height, int width, int esc, int orient, int weight,
        uint italic, uint underline, uint strike, uint charset, uint outPrecision, uint clipPrecision,
        uint quality, uint pitchAndFamily, string face);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string name);

    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);
}