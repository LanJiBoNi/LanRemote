// InjectProbe —— 输入通道取证工具
// 目的：把「哪种注入方式能进游戏」变成可测的数据。
// 做法：同一进程里同时挂低级钩子（看 LLMHF_INJECTED 标记）+ 注册 Raw Input（看游戏真正读的那条队列），
//      然后依次用不同 API 注入，记录两边各自看到了什么。
// 安全：自己开一个全屏置顶窗口承接所有注入，不会让点击落到别人的窗口/游戏里。
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace InjectProbe;

internal static class Program
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;
    private const int LLMHF_INJECTED = 0x00000001;

    private const uint WM_INPUT = 0x00FF;
    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_KEYDOWN = 0x0100;
    private const uint RID_INPUT = 0x10000003;
    private const uint RIDEV_INPUTSINK = 0x00000100;
    private const int RIM_TYPEMOUSE = 0;
    private const int RIM_TYPEKEYBOARD = 1;

    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;

    private static readonly List<string> Events = new();
    private static readonly object Gate = new();
    private static string _label = "(idle)";
    private static IntPtr _hwnd;
    private static HookProc _mouseProc, _kbProc;
    private static IntPtr _hMouse, _hKb;
    private static WndProc _wndProc;

    private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);
    private delegate IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] private struct MSLLHOOKSTRUCT { public POINT pt; public uint mouseData; public uint flags; public uint time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct RAWINPUTDEVICE { public ushort usUsagePage, usUsage; public uint dwFlags; public IntPtr hwndTarget; }
    [StructLayout(LayoutKind.Sequential)] private struct RAWINPUTHEADER { public uint dwType, dwSize; public IntPtr hDevice, wParam; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINTER_INFO
    {
        public uint pointerType, pointerId, frameId, pointerFlags;
        public IntPtr sourceDevice, hwndTarget;
        public POINT ptPixelLocation, ptHimetricLocation, ptPixelLocationRaw, ptHimetricLocationRaw;
        public uint dwTime, historyCount;
        public int InputData;
        public uint dwKeyStates;
        public ulong PerformanceCount;
        public int ButtonChangeType;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINTER_TOUCH_INFO
    {
        public POINTER_INFO pointerInfo;
        public uint touchFlags, touchMask;
        public RECT rcContact, rcContactRaw;
        public uint orientation, pressure;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINTER_TYPE_INFO { public uint type; public POINTER_TOUCH_INFO touchInfo; }

    [StructLayout(LayoutKind.Sequential)] private struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct HARDWAREINPUT { public uint uMsg; public ushort wParamL, wParamH; }
    [StructLayout(LayoutKind.Explicit)] private struct INPUTUNION { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; [FieldOffset(0)] public HARDWAREINPUT hi; }
    [StructLayout(LayoutKind.Sequential)] private struct INPUT { public uint type; public INPUTUNION u; }

    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int id, HookProc cb, IntPtr hMod, uint tid);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr h, int nCode, IntPtr w, IntPtr l);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string name);
    [DllImport("user32.dll")] private static extern int GetMessage(out MSG m, IntPtr h, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG m);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref MSG m);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint tid, uint msg, IntPtr w, IntPtr l);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [StructLayout(LayoutKind.Sequential)] private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public POINT pt; }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(uint ex, string cls, string name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowLongPtr(IntPtr h, int idx, IntPtr proc);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr DefWindowProc(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] devs, uint num, uint size);
    [DllImport("user32.dll")] private static extern int GetRawInputData(IntPtr raw, uint cmd, IntPtr data, ref uint size, uint headerSize);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, int dx, int dy, uint data, IntPtr extra);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, INPUT[] inputs, int size);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool InitializeTouchInjection(uint maxCount, uint mode);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool InjectTouchInput(uint count, POINTER_TOUCH_INFO[] contacts);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr CreateSyntheticPointerDevice(uint pointerType, uint maxCount, uint mode);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool InjectSyntheticPointerInput(IntPtr dev, POINTER_TYPE_INFO[] info, uint count);
    [DllImport("user32.dll")] private static extern void DestroySyntheticPointerDevice(IntPtr dev);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int idx);
    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(IntPtr ctx);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr h);

    private static void Log(string s)
    {
        lock (Gate) Events.Add(s);
        Console.WriteLine(s);
    }

    private static IntPtr MouseHook(int code, IntPtr w, IntPtr l)
    {
        if (code >= 0)
        {
            var st = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(l);
            bool injected = (st.flags & LLMHF_INJECTED) != 0;
            string msg = (int)w switch { 0x0200 => "MOVE", 0x0201 => "DOWN", 0x0202 => "UP", 0x020A => "WHEEL", _ => "0x" + ((int)w).ToString("X4") };
            Log($"[HOOK:{_label}] {msg} injected={(injected ? 1 : 0)} pt=({st.pt.X},{st.pt.Y}) extra=0x{st.dwExtraInfo.ToInt64():X}");
        }
        return CallNextHookEx(_hMouse, code, w, l);
    }

    private static IntPtr KbHook(int code, IntPtr w, IntPtr l)
    {
        if (code >= 0)
        {
            var st = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(l);
            bool injected = (st.flags & LLMHF_INJECTED) != 0;
            Log($"[HOOK:{_label}] KEY vk=0x{st.vkCode:X2} injected={(injected ? 1 : 0)}");
        }
        return CallNextHookEx(_hKb, code, w, l);
    }

    private static IntPtr OnWnd(IntPtr hWnd, uint msg, IntPtr w, IntPtr l)
    {
        switch (msg)
        {
            case WM_INPUT:
            {
                uint size = 0;
                GetRawInputData(l, RID_INPUT, IntPtr.Zero, ref size, (uint)Marshal.SizeOf<RAWINPUTHEADER>());
                if (size > 0)
                {
                    IntPtr buf = Marshal.AllocHGlobal((int)size);
                    try
                    {
                        if (GetRawInputData(l, RID_INPUT, buf, ref size, (uint)Marshal.SizeOf<RAWINPUTHEADER>()) == (int)size)
                        {
                            var hdr = Marshal.PtrToStructure<RAWINPUTHEADER>(buf);
                            int off = Marshal.SizeOf<RAWINPUTHEADER>();
                            if (hdr.dwType == RIM_TYPEMOUSE)
                            {
                                ushort flags = (ushort)Marshal.ReadInt16(buf, off);
                                int lx = Marshal.ReadInt32(buf, off + 12);
                                int ly = Marshal.ReadInt32(buf, off + 16);
                                Log($"[RAW:{_label}] MOUSE hDevice=0x{hdr.hDevice.ToInt64():X} flags=0x{flags:X2} last=({lx},{ly})");
                            }
                            else if (hdr.dwType == RIM_TYPEKEYBOARD)
                            {
                                ushort vk = (ushort)Marshal.ReadInt16(buf, off + 6);
                                Log($"[RAW:{_label}] KEY hDevice=0x{hdr.hDevice.ToInt64():X} vk=0x{vk:X2}");
                            }
                        }
                    }
                    finally { Marshal.FreeHGlobal(buf); }
                }
                break;
            }
            case WM_LBUTTONDOWN:
                Log($"[WIN:{_label}] LBUTTONDOWN 送达本窗口");
                break;
            case WM_KEYDOWN:
                Log($"[WIN:{_label}] KEYDOWN vk=0x{w.ToInt64():X} 送达本窗口");
                break;
        }
        return DefWindowProc(hWnd, msg, w, l);
    }

    private static void RunMessageLoop()
    {
        while (GetMessage(out var m, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref m);
            DispatchMessage(ref m);
        }
    }

    private static POINT Center() => new() { X = GetSystemMetrics(0) / 2, Y = GetSystemMetrics(1) / 2 };

    // ---------- 虚拟 HID 驱动通道 ----------
    private const uint IOCTL_LANREMOTE_VHID_SUBMIT = 0x80002000; // CTL_CODE(0x8000,0x800,METHOD_BUFFERED,ANY)
    private static IntPtr _hid = IntPtr.Zero;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr sa, uint disp, uint flags, IntPtr tmpl);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(IntPtr h, uint code, byte[] inBuf, int inLen, byte[] outBuf, int outLen, out int ret, IntPtr ov);

    private static string OpenHid()
    {
        _hid = CreateFileW(@"\\.\LanRemoteVhid", 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (_hid == IntPtr.Zero || _hid == new IntPtr(-1))
            return $"打开设备失败 err={Marshal.GetLastWin32Error()}（驱动未安装或未启动）";
        return "ok";
    }

    private static string SubmitHid(byte reportId, byte[] payload)
    {
        var buf = new byte[64];
        buf[0] = reportId;
        buf[1] = (byte)payload.Length;
        Array.Copy(payload, 0, buf, 2, payload.Length);
        if (!DeviceIoControl(_hid, IOCTL_LANREMOTE_VHID_SUBMIT, buf, buf.Length, null, 0, out int ret, IntPtr.Zero))
            return $"上报失败 err={Marshal.GetLastWin32Error()}";
        return "ok";
    }

    private static string InjectVirtualHid()
    {
        if (_hid == IntPtr.Zero)
        {
            var opened = OpenHid();
            if (opened != "ok") return opened;
        }

        // 键盘（Report ID 1，8 字节）：F24 (HID usage 0x73) 按下 → 抬起
        var k = SubmitHid(1, new byte[] { 0x00, 0x00, 0x73, 0, 0, 0, 0, 0 });
        if (k != "ok") return k;
        Thread.Sleep(40);
        SubmitHid(1, new byte[] { 0x00, 0x00, 0, 0, 0, 0, 0, 0 });
        Thread.Sleep(40);

        // 相对鼠标（Report ID 2，7 字节）：按键 + int16 dx + int16 dy + 滚轮 + 横滚
        SubmitHid(2, new byte[] { 0x00, 40, 0, 24, 0, 0, 0 });
        Thread.Sleep(40);
        SubmitHid(2, new byte[] { 0x01, 0, 0, 0, 0, 0, 0 });   // 左键按下
        Thread.Sleep(40);
        SubmitHid(2, new byte[] { 0x00, 0, 0, 0, 0, 0, 0 });   // 抬起
        Thread.Sleep(40);
        SubmitHid(2, new byte[] { 0x00, 0, 0, 0, 0, 1, 0 });   // 滚轮一格
        return "ok";
    }

    /// <summary>绝对鼠标（Report ID 3，7 字节）：把光标定位到画面中心再点一下。</summary>
    private static string InjectVirtualHidAbs()
    {
        if (_hid == IntPtr.Zero)
        {
            var opened = OpenHid();
            if (opened != "ok") return opened;
        }

        const ushort x = 16384, y = 16384;
        var move = new byte[] { 0x00, (byte)(x & 0xFF), (byte)(x >> 8), (byte)(y & 0xFF), (byte)(y >> 8), 0, 0 };

        var r = SubmitHid(3, move);
        if (r != "ok") return r;
        Thread.Sleep(60);

        var down = (byte[])move.Clone(); down[0] = 0x01;
        SubmitHid(3, down);
        Thread.Sleep(60);

        var up = (byte[])move.Clone(); up[0] = 0x00;
        SubmitHid(3, up);
        return "ok";
    }

    private static string InjectMouseEvent(POINT p)
    {
        int w = GetSystemMetrics(0), h = GetSystemMetrics(1);
        int nx = (int)(p.X * 65535.0 / (w - 1)), ny = (int)(p.Y * 65535.0 / (h - 1));
        mouse_event(MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE, nx, ny, 0, IntPtr.Zero);
        Thread.Sleep(60);
        mouse_event(MOUSEEVENTF_MOVE, 40, 24, 0, IntPtr.Zero);
        Thread.Sleep(120);
        mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, IntPtr.Zero);
        Thread.Sleep(60);
        mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, IntPtr.Zero);
        return "ok";
    }

    private static string InjectSendInput(POINT p)
    {
        int w = GetSystemMetrics(0), h = GetSystemMetrics(1);
        int nx = (int)(p.X * 65535.0 / (w - 1)), ny = (int)(p.Y * 65535.0 / (h - 1));
        var arr = new INPUT[4];
        arr[0].type = 0; arr[0].u.mi = new MOUSEINPUT { dx = nx, dy = ny, dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE };
        arr[1].type = 0; arr[1].u.mi = new MOUSEINPUT { dx = 40, dy = 24, dwFlags = MOUSEEVENTF_MOVE };
        arr[2].type = 0; arr[2].u.mi = new MOUSEINPUT { dwFlags = MOUSEEVENTF_LEFTDOWN };
        arr[3].type = 0; arr[3].u.mi = new MOUSEINPUT { dwFlags = MOUSEEVENTF_LEFTUP };
        uint sent = SendInput(4, arr, Marshal.SizeOf<INPUT>());
        return sent == 4 ? "ok" : $"返回 {sent}, err={Marshal.GetLastWin32Error()}";
    }

    private static string InjectKey(int vk)
    {
        var arr = new INPUT[2];
        arr[0].type = 1; arr[0].u.ki = new KEYBDINPUT { wVk = (ushort)vk, dwFlags = 0 };
        arr[1].type = 1; arr[1].u.ki = new KEYBDINPUT { wVk = (ushort)vk, dwFlags = 0x0002 };
        uint sent = SendInput(2, arr, Marshal.SizeOf<INPUT>());
        return sent == 2 ? "ok" : $"返回 {sent}";
    }

    private static POINTER_TOUCH_INFO MakeTouch(POINT p, uint flags, uint id) => new()
    {
        pointerInfo = new POINTER_INFO
        {
            pointerType = 2,
            pointerId = id,
            pointerFlags = flags,
            ptPixelLocation = p,
            ptHimetricLocation = p,
            ptPixelLocationRaw = p,
            ptHimetricLocationRaw = p,
        },
        touchFlags = 0,
        touchMask = 0x1,
        rcContact = new RECT { L = p.X - 4, T = p.Y - 4, R = p.X + 4, B = p.Y + 4 },
        rcContactRaw = new RECT { L = p.X - 4, T = p.Y - 4, R = p.X + 4, B = p.Y + 4 },
        pressure = 32000,
    };

    private static string InjectTouch(POINT p)
    {
        if (!InitializeTouchInjection(1, 1)) // 1 = POINTER_FEEDBACK_DEFAULT
            return $"InitializeTouchInjection 失败 err={Marshal.GetLastWin32Error()}";
        const uint DOWN = 0x00000002 | 0x00000004 | 0x00010000;
        const uint UP = 0x00000002 | 0x00040000;
        var c = MakeTouch(p, DOWN, 1);
        if (!InjectTouchInput(1, new[] { c })) return $"InjectTouchInput(DOWN) 失败 err={Marshal.GetLastWin32Error()}";
        Thread.Sleep(80);
        c.pointerInfo.pointerFlags = UP;
        if (!InjectTouchInput(1, new[] { c })) return $"InjectTouchInput(UP) 失败 err={Marshal.GetLastWin32Error()}";
        return "ok";
    }

    private static string InjectSynPointer(POINT p, uint pointerType, string name)
    {
        IntPtr dev = CreateSyntheticPointerDevice(pointerType, 1, 1); // 1 = POINTER_FEEDBACK_DEFAULT
        if (dev == IntPtr.Zero) return $"CreateSyntheticPointerDevice({name}) 失败 err={Marshal.GetLastWin32Error()}";
        try
        {
            const uint DOWN = 0x00000002 | 0x00000004 | 0x00010000;
            const uint UP = 0x00000002 | 0x00040000;
            var info = new POINTER_TYPE_INFO[1];
            info[0].type = pointerType;
            info[0].touchInfo = MakeTouch(p, DOWN, 2);
            if (!InjectSyntheticPointerInput(dev, info, 1)) return $"InjectSyntheticPointerInput(DOWN) 失败 err={Marshal.GetLastWin32Error()}";
            Thread.Sleep(80);
            info[0].touchInfo.pointerInfo.pointerFlags = UP;
            if (!InjectSyntheticPointerInput(dev, info, 1)) return $"InjectSyntheticPointerInput(UP) 失败 err={Marshal.GetLastWin32Error()}";
            return "ok";
        }
        finally { DestroySyntheticPointerDevice(dev); }
    }

    private static readonly ManualResetEventSlim UiReady = new(false);
    private static string _uiInfo = "";
    private static uint _uiThreadId;

    // 低级钩子的回调必须由「装钩子那个线程」泵消息才能收到，所以钩子/窗口/RawInput 全放同一个线程。
    private static void UiThread()
    {
        _uiThreadId = GetCurrentThreadId();
        _mouseProc = MouseHook; _kbProc = KbHook; _wndProc = OnWnd;
        _hMouse = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, GetModuleHandle(null), 0);
        _hKb = SetWindowsHookEx(WH_KEYBOARD_LL, _kbProc, GetModuleHandle(null), 0);

        int sw = GetSystemMetrics(0), sh = GetSystemMetrics(1);
        _hwnd = CreateWindowEx(0x8, "STATIC", "InjectProbe", 0x80000000 | 0x10000000, 0, 0, sw, sh, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (_hwnd != IntPtr.Zero)
        {
            SetWindowLongPtr(_hwnd, -4, Marshal.GetFunctionPointerForDelegate(_wndProc));
            SetWindowPos(_hwnd, new IntPtr(-1), 0, 0, sw, sh, 0x40);
        }

        var rid = new[]
        {
            new RAWINPUTDEVICE { usUsagePage = 1, usUsage = 2, dwFlags = RIDEV_INPUTSINK, hwndTarget = _hwnd },
            new RAWINPUTDEVICE { usUsagePage = 1, usUsage = 6, dwFlags = RIDEV_INPUTSINK, hwndTarget = _hwnd },
        };
        bool ridOk = RegisterRawInputDevices(rid, 2, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());

        _uiInfo = $"钩子 mouse={_hMouse != IntPtr.Zero} kb={_hKb != IntPtr.Zero}  全屏承接窗口={_hwnd != IntPtr.Zero}  RawInput={ridOk} err={Marshal.GetLastWin32Error()}";
        UiReady.Set();
        RunMessageLoop();
    }

    private static int Main()
    {
        try { SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch { }

        var ui = new Thread(UiThread) { IsBackground = true };
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        UiReady.Wait(5000);

        int sw = GetSystemMetrics(0), sh = GetSystemMetrics(1);
        Console.WriteLine($"InjectProbe  session={Process.GetCurrentProcess().SessionId}  屏幕={sw}x{sh}");
        Console.WriteLine($"  {_uiInfo}");
        Console.WriteLine("  ⚠ 注入只落在本进程的全屏窗口上，不会点到其他程序");
        Thread.Sleep(800);

        var p = Center();
        var results = new List<(string name, string api, int hook, int inj, int raw, int win)>();

        void Step(string label, Func<string> act)
        {
            _label = label;
            Thread.Sleep(250);
            int h0, i0, r0, w0;
            lock (Gate) { h0 = Count("HOOK:"); i0 = CountInjected(); r0 = Count("RAW:"); w0 = Count("WIN:"); }
            string api;
            try { api = act(); } catch (Exception ex) { api = "异常: " + ex.Message; }
            Thread.Sleep(600);
            int h1, i1, r1, w1;
            lock (Gate) { h1 = Count("HOOK:"); i1 = CountInjected(); r1 = Count("RAW:"); w1 = Count("WIN:"); }
            results.Add((label, api, h1 - h0, i1 - i0, r1 - r0, w1 - w0));
            Console.WriteLine($"--- {label}: api={api} 钩子={h1 - h0}(其中injected {i1 - i0}) RawInput={r1 - r0} 窗口收到={w1 - w0}");
        }

        Step("mouse_event", () => InjectMouseEvent(p));
        Step("SendInput", () => InjectSendInput(p));
        Step("SendInput键", () => InjectKey(0x87));
        Step("Touch注入", () => InjectTouch(p));
        Step("SynPtr-Touch", () => InjectSynPointer(p, 2, "touch"));
        Step("SynPtr-Pen", () => InjectSynPointer(p, 3, "pen"));
        Step("虚拟HID驱动", () => InjectVirtualHid());
        Step("虚拟HID-绝对", () => InjectVirtualHidAbs());
        _label = "(idle)";
        Thread.Sleep(300);

        Console.WriteLine();
        Console.WriteLine("=== 汇总 ===");
        Console.WriteLine($"{"方式",-14}{"API结果",-34}{"钩子",-6}{"夹带INJECTED",-14}{"RawInput",-10}{"窗口消息"}");
        foreach (var r in results)
            Console.WriteLine($"{r.name,-14}{r.api,-34}{r.hook,-6}{r.inj,-14}{r.raw,-10}{r.win}");

        if (_hwnd != IntPtr.Zero) DestroyWindow(_hwnd);
        PostThreadMessage(_uiThreadId, 0x0012, IntPtr.Zero, IntPtr.Zero);
        return 0;
    }

    private static int Count(string prefix)
    {
        int n = 0;
        foreach (var e in Events) if (e.StartsWith("[" + prefix)) n++;
        return n;
    }

    private static int CountInjected()
    {
        int n = 0;
        foreach (var e in Events) if (e.Contains("injected=1")) n++;
        return n;
    }
}