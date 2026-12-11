using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using LanRemote.Shared;

namespace LanRemote.Agent.Desktop;

/// <summary>
/// 安全桌面（UAC / 登录 / 锁屏）上的键鼠注入。
///
/// 背景：这些界面运行在 Winlogon 安全桌面上。桌面是"线程属性"，不是进程属性：
/// 谁调 SendInput，就看那个线程绑在哪块桌面上。所以这里专门起一条线程，
/// 它一出生（还没有任何窗口、钩子）就先绑到安全桌面，之后安全桌面上的
/// 键鼠指令全部交给它执行。
///
/// 实测（MENGYAN，2026-12-11）另起一个进程放到 winsta0\Winlogon 上是走不通的：
/// CreateProcessW 成功，但进程立刻以 0xC0000142（DLL 初始化失败）退出。
/// 进程内专用线程没有这个问题。
///
/// 兜底：原生注入没被系统认下时（Winlogon 桌面对模拟输入有额外限制），
/// 用界面自动化（UI Automation）直接触发光标下的按钮，UAC 的"是 / 否"照样能点。
/// </summary>
public static unsafe class SecureInputAgent
{
    private const string Tag = "[安全桌面]";

    // ── 与注入端共享的状态 ──
    private static long _notes;
    private static volatile string _lastNote = string.Empty;

    /// <summary>当前桌面是不是安全桌面（UAC / 登录 / 锁屏）。</summary>
    public static bool IsSecureDesktopActive()
    {
        // 2026-12-11 停用：这条专用线程本身就是"UAC 之后键鼠永久失灵"的元凶——
        // 它在进程内 SetThreadDesktop 到 Winlogon，一旦绑过，整个进程的注入就废掉
        // （换线程、回 Default 都救不回来，只能重启 worker）。
        // 安全桌面上的点击改由独立子进程处理，主进程绝不切桌面。
        return false;
    }

    private static bool IsSecureDesktopActiveLegacy()
    {
        string name = SecureDesktop.CurrentName;
        return !string.IsNullOrEmpty(name)
               && !name.Equals("Default", StringComparison.OrdinalIgnoreCase)
               && !name.Equals("Unknown", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 一次性子进程入口（--uia-click --x N --y N）：自己绑到当前输入桌面（UAC 时是 Winlogon），
    /// 用界面自动化触发该坐标处的按钮，然后退出。
    /// 主进程绝不自己切桌面，因为那会把整个进程的注入能力永久弄坏；子进程被污染无所谓。
    /// </summary>
    public static int RunUiaHelper(string[] args)
    {
        int x = 0, y = 0;
        string log = string.Empty;
        for (int i = 0; i < args.Length - 1; i++)
        {
            switch (args[i])
            {
                case "--x": int.TryParse(args[i + 1], out x); break;
                case "--y": int.TryParse(args[i + 1], out y); break;
                case "--log": log = args[i + 1]; break;
            }
        }

        if (!string.IsNullOrEmpty(log)) Log.Init(log, "LanRemote.SecureHelper");

        // 看护线程要跑一拍才能拿到当前输入桌面的句柄
        SecureDesktop.StartWatcher();
        Thread.Sleep(650);

        IntPtr desk = SecureDesktop.TryGetHandle();
        if (desk == IntPtr.Zero)
        {
            Log.Warn("安全桌面助手：拿不到安全桌面句柄（可能已经退回普通桌面）");
            return 3;
        }

        if (!SetThreadDesktop(desk))
        {
            Log.Warn($"安全桌面助手：绑定桌面「{SecureDesktop.CurrentName}」失败，错误 {Marshal.GetLastWin32Error()}");
            return 4;
        }

        _comHr = CoInitializeEx(IntPtr.Zero, 0);
        if (_comHr < 0)
        {
            Log.Warn($"安全桌面助手：COM 初始化失败 0x{_comHr:X8}");
            return 5;
        }

        Log.Info($"安全桌面助手：在 ({x},{y}) 上触发界面自动化");
        string result = UiaInvokeAt(x, y);
        Log.Info($"安全桌面助手：{result}");
        return 0;
    }

    /// <summary>主进程入口：起一次上面那个子进程（同步等它干完，最多 6 秒）。</summary>
    public static void RunHelperProcess(int x, int y)
    {
        try
        {
            string exe = Environment.ProcessPath ?? string.Empty;
            if (string.IsNullOrEmpty(exe)) return;

            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = AppContext.BaseDirectory,
            };
            psi.ArgumentList.Add("--uia-click");
            psi.ArgumentList.Add("--x");
            psi.ArgumentList.Add(x.ToString());
            psi.ArgumentList.Add("--y");
            psi.ArgumentList.Add(y.ToString());

            using var p = Process.Start(psi);
            if (p != null && !p.WaitForExit(6000))
            {
                try { p.Kill(true); } catch { }
            }

            Log.Info($"安全桌面助手已执行（{x},{y}）");
        }
        catch (Exception ex)
        {
            Log.Warn($"安全桌面助手启动失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 把一条注入指令交给安全桌面专用线程执行（同步等结果）。
    /// 返回 false 表示没法在安全桌面上执行，调用方回退到原来的本地注入路径。
    /// 协议：MA x y / MM dx dy / MD|MU l|r|m|x1|x2 / MW|MH delta / KD|KU scan ext
    /// </summary>
    public static bool TrySend(string line)
    {
        if (!IsSecureDesktopActive()) return false;

        BlockingCollection<Job>? queue = GetQueue();
        if (queue == null) return false;

        var job = new Job { Line = line };
        try
        {
            queue.Add(job);
        }
        catch (Exception ex)
        {
            Note($"指令排队失败：{ex.GetType().Name}");
            return false;
        }

        if (!job.Done.Wait(3000))
        {
            Note($"专用线程 3 秒没有完成指令（{line}），放弃本次");
            return false;
        }

        return job.Ok;
    }

    /// <summary>取走"最近一次安全桌面注入是怎么完成的"，写进点击诊断。</summary>
    public static string TakeNote()
    {
        string note = _lastNote;
        _lastNote = string.Empty;
        return note;
    }

    private static void Note(string message)
    {
        long n = Interlocked.Increment(ref _notes);
        if (n > 16 && n % 40 != 0) return;
        Log.Info($"{Tag} {message}");
    }

    // ───────────────────────── 专用线程 ─────────────────────────

    private sealed class Job
    {
        public string Line = string.Empty;
        public readonly ManualResetEventSlim Done = new(false);
        public bool Ok;
    }

    private static readonly object Gate = new();
    private static readonly ManualResetEventSlim Bound = new(false);
    private static BlockingCollection<Job>? _queue;
    private static Thread? _thread;
    private static long _threadVersion = -1;
    private static bool _threadBound;
    private static string _threadError = string.Empty;
    private static int _comHr = -1;
    private static int _dumpedVersion = -1;

    /// <summary>拿到"绑定在当前安全桌面上"的那条线程的任务队列，没有就现起一条。</summary>
    private static BlockingCollection<Job>? GetQueue()
    {
        lock (Gate)
        {
            long version = SecureDesktop.Version;
            if (_thread is { IsAlive: true } && _threadBound && _threadVersion == version)
            {
                return _queue;
            }

            IntPtr desk = SecureDesktop.TryGetHandle();
            if (desk == IntPtr.Zero)
            {
                Note("拿不到安全桌面的句柄，本次注入只能回退本地路径");
                return null;
            }

            // 桌面换过了：旧线程留在已经不再显示的那块桌面上，让它收工，换一条新线程
            try { _queue?.CompleteAdding(); } catch { }

            var queue = new BlockingCollection<Job>();
            Bound.Reset();
            _queue = queue;
            _threadBound = false;
            _threadError = string.Empty;
            _threadVersion = version;
            _thread = new Thread(() => SecureLoop(desk, queue, version))
            {
                IsBackground = true,
                Name = "secure-input",
            };
            _thread.Start();

            if (!Bound.Wait(2000))
            {
                Note("专用注入线程 2 秒内没有绑定到安全桌面");
                return null;
            }

            if (!_threadBound)
            {
                Note($"专用注入线程绑定安全桌面失败：{_threadError}");
                return null;
            }

            Note($"专用注入线程已就绪：桌面「{SecureDesktop.CurrentName}」，线程桌面「{ThreadDesktopName()}」");
            return queue;
        }
    }

    private static void SecureLoop(IntPtr desk, BlockingCollection<Job> queue, long version)
    {
        try
        {
            // 线程做的第一件事就是绑桌面：这时它还没有任何窗口/钩子，SetThreadDesktop 才会成功。
            bool bound = SetThreadDesktop(desk);
            if (!bound) _threadError = $"SetThreadDesktop 失败，错误 {Marshal.GetLastWin32Error()}";
            _threadBound = bound;
            _dumpedVersion = -1;
            Bound.Set();
            if (!bound) return;

            // 界面自动化需要 COM；MTA 即可
            _comHr = CoInitializeEx(IntPtr.Zero, 0);

            foreach (var job in queue.GetConsumingEnumerable())
            {
                try
                {
                    job.Ok = Handle(job.Line);
                }
                catch (Exception ex)
                {
                    Note($"注入指令执行失败：{ex.GetType().Name} {ex.Message}");
                    job.Ok = false;
                }
                finally
                {
                    job.Done.Set();
                }
            }
        }
        catch (Exception ex)
        {
            _threadError = ex.Message;
            _threadBound = false;
            Bound.Set();
        }
    }

    private static bool Handle(string line)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return false;

        switch (parts[0])
        {
            case "MA" when parts.Length >= 3:
                MoveAbsolute(int.Parse(parts[1]), int.Parse(parts[2]));
                return true;

            case "MM" when parts.Length >= 3:
                return SendRelative(int.Parse(parts[1]), int.Parse(parts[2])) > 0;

            case "MD":
                return Button(parts.Length >= 2 ? parts[1] : "l", true);

            case "MU":
                return Button(parts.Length >= 2 ? parts[1] : "l", false);

            case "MW" when parts.Length >= 2:
                return Wheel(int.Parse(parts[1]), 0x0800) > 0;

            case "MH" when parts.Length >= 2:
                return Wheel(int.Parse(parts[1]), 0x01000) > 0;

            case "KD" when parts.Length >= 2:
                return Key(int.Parse(parts[1]), parts.Length >= 3 && parts[2] == "1", true);

            case "KU" when parts.Length >= 2:
                return Key(int.Parse(parts[1]), parts.Length >= 3 && parts[2] == "1", false);

            default:
                return false;
        }
    }

    // ───────────────────────── 原生注入 ─────────────────────────

    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;
    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_XDOWN = 0x0080;
    private const uint MOUSEEVENTF_XUP = 0x0100;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
    private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_SCANCODE = 0x0008;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;
    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int VK_LBUTTON = 0x01;

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct INPUTUNION
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public INPUTUNION u;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT point);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetThreadDesktop(IntPtr desktop);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetThreadDesktop(uint threadId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformationW(IntPtr obj, int index, StringBuilder info, int length, out int needed);

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, uint coInit);

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(ref Guid clsid, IntPtr punkOuter, uint dwClsContext, ref Guid riid, out IntPtr ppv);

    private static string ThreadDesktopName()
    {
        try
        {
            var sb = new StringBuilder(256);
            if (GetUserObjectInformationW(GetThreadDesktop(GetCurrentThreadId()), 2, sb, sb.Capacity * 2, out _))
            {
                return sb.ToString();
            }
        }
        catch
        {
            // 排障信息拿不到就算了
        }

        return "未知";
    }

    private static void MoveAbsolute(int x, int y)
    {
        int vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vw = Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN));
        int vh = Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN));

        // 先把光标真的挪过去（UAC 界面上的按钮命中测试依赖光标位置），
        // 再补一条绝对移动报文，两条路都走一遍更稳。
        SetCursorPos(x, y);

        var input = new INPUT { type = INPUT_MOUSE };
        input.u.mi.dx = (int)Math.Clamp((long)(x - vx) * 65535 / Math.Max(1, vw - 1), 0, 65535);
        input.u.mi.dy = (int)Math.Clamp((long)(y - vy) * 65535 / Math.Max(1, vh - 1), 0, 65535);
        input.u.mi.dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK;
        SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
    }

    private static uint SendRelative(int dx, int dy)
    {
        var input = new INPUT { type = INPUT_MOUSE };
        input.u.mi.dx = dx;
        input.u.mi.dy = dy;
        input.u.mi.dwFlags = MOUSEEVENTF_MOVE;
        return SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
    }

    private static uint ButtonDown(string which, bool down, out uint flags)
    {
        flags = 0;
        var input = new INPUT { type = INPUT_MOUSE };
        switch (which)
        {
            case "r":
                flags = down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP;
                break;
            case "m":
                flags = down ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP;
                break;
            case "x1":
                flags = down ? MOUSEEVENTF_XDOWN : MOUSEEVENTF_XUP;
                input.u.mi.mouseData = 1;
                break;
            case "x2":
                flags = down ? MOUSEEVENTF_XDOWN : MOUSEEVENTF_XUP;
                input.u.mi.mouseData = 2;
                break;
            default:
                flags = down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP;
                break;
        }

        input.u.mi.dwFlags = flags;
        return SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
    }

    private static bool Button(string which, bool down)
    {
        uint sent = ButtonDown(which, down, out _);
        if (which != "l" || !down)
        {
            return sent > 0;
        }

        // ── 实测：专用线程上的原生注入，安全桌面到底认不认 ──
        Thread.Sleep(20);
        bool registered = LeftButtonDown();
        Note($"原生注入实测：SendInput={sent} 错误={Marshal.GetLastWin32Error()} " +
             $"左键按下={(registered ? 1 : 0)} 线程桌面「{ThreadDesktopName()}」");
        if (registered)
        {
            _lastNote = "原生注入已被系统接受";
            return true;
        }

        // ── 兜底：界面自动化直接触发光标下的按钮（UAC 的"是 / 否"） ──
        GetCursorPos(out POINT p);
        string result = UiaInvokeAt(p.X, p.Y);
        Note(result);
        _lastNote = result;
        return result.Contains("已触发");
    }

    private static bool LeftButtonDown() => (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0;

    private static uint Wheel(int delta, uint flag)
    {
        var input = new INPUT { type = INPUT_MOUSE };
        input.u.mi.dwFlags = flag;
        input.u.mi.mouseData = unchecked((uint)delta);
        return SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
    }

    private static bool Key(int scanCode, bool extended, bool down)
    {
        uint flags = KEYEVENTF_SCANCODE;
        if (extended) flags |= KEYEVENTF_EXTENDEDKEY;
        if (!down) flags |= KEYEVENTF_KEYUP;

        var input = new INPUT { type = INPUT_KEYBOARD };
        input.u.ki.wScan = (ushort)scanCode;
        input.u.ki.dwFlags = flags;

        uint sent = SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
        if (down)
        {
            Note($"键盘原生注入实测：扫描码 {scanCode} SendInput={sent} 错误={Marshal.GetLastWin32Error()} " +
                 $"前台窗口=0x{GetForegroundWindow():X} 线程桌面「{ThreadDesktopName()}」");
        }

        _lastNote = string.Empty;
        return sent > 0;
    }

    // ───────────────────────── 界面自动化兜底 ─────────────────────────
    // 槽位按本机 Windows SDK 的 UIAutomationClient.idl 核对（IUnknown 的 0~2 之后再数）：
    //   IUIAutomation：ElementFromHandle=6，ElementFromPoint=7，RawViewWalker=16，CreateTrueCondition=21
    //   IUIAutomationElement：FindAll=6，GetCurrentPatternAs=14，CurrentControlType=21，CurrentName=23
    //   IUIAutomationTreeWalker：GetParentElement=3
    //   IUIAutomationElementArray：GetElement=3，Length=4

    private static readonly Guid ClsidCuiAutomation = new("FF48DBA4-60EF-4201-AA87-54103EEF594E");
    private static readonly Guid IidUnknown = new("00000000-0000-0000-C000-000000000046");
    private static readonly Guid IidInvokePattern = new("FB377FBE-8EA6-46D5-9C73-6499642D3059");

    private const int UIA_IsInvokePatternAvailablePropertyId = 30031;
    private const int UIA_InvokePatternId = 10000;
    private const int TreeScope_Descendants = 4;

    private static IntPtr Slot(IntPtr obj, int index)
        => Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj), index * IntPtr.Size);

    private static string Describe(IntPtr element)
    {
        int type = 0;
        string name = string.Empty;
        try
        {
            var getType = (delegate* unmanaged[Stdcall]<IntPtr, out int, int>)(Slot(element, 21).ToPointer());
            getType(element, out type);
        }
        catch
        {
            // 取不到类型按 0 算
        }

        try
        {
            var getName = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)(Slot(element, 23).ToPointer());
            int hr = getName(element, out IntPtr bstr);
            if (hr >= 0 && bstr != IntPtr.Zero)
            {
                int length = Marshal.ReadInt32(bstr, -4);
                if (length is >= 0 and <= 2048 && length % 2 == 0)
                {
                    name = Marshal.PtrToStringBSTR(bstr) ?? string.Empty;
                }

                Marshal.FreeBSTR(bstr);
            }
        }
        catch
        {
            // 名字拿不到就空着
        }

        return $"类型{type}「{name}」";
    }

    private static bool CanInvoke(IntPtr element)
    {
        try
        {
            var getProperty = (delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr, int>)(Slot(element, 10).ToPointer());
            IntPtr buffer = Marshal.AllocHGlobal(16);
            try
            {
                for (int i = 0; i < 16; i++) Marshal.WriteByte(buffer, i, 0);
                int hr = getProperty(element, UIA_IsInvokePatternAvailablePropertyId, buffer);
                if (hr < 0) return false;

                // VARIANT：vt=VT_BOOL(11)，值在偏移 8
                ushort vt = (ushort)Marshal.ReadInt16(buffer);
                return vt == 11 && Marshal.ReadInt32(buffer, 8) != 0;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch
        {
            return false;
        }
    }

    private static int Invoke(IntPtr element)
    {
        Guid iid = IidInvokePattern;
        var getPattern = (delegate* unmanaged[Stdcall]<IntPtr, int, Guid*, out IntPtr, int>)(Slot(element, 14).ToPointer());
        int hr = getPattern(element, UIA_InvokePatternId, &iid, out IntPtr pattern);
        if (hr < 0 || pattern == IntPtr.Zero) return hr;

        try
        {
            var invoke = (delegate* unmanaged[Stdcall]<IntPtr, int>)(Slot(pattern, 3).ToPointer());
            return invoke(pattern);
        }
        finally
        {
            Marshal.Release(pattern);
        }
    }

    /// <summary>触发屏幕坐标 (x, y) 处最里层可触发的那个界面元素。</summary>
    private static string UiaInvokeAt(int x, int y)
    {
        if (_comHr < 0) return "界面自动化不可用（COM 没初始化）";

        Guid clsid = ClsidCuiAutomation;
        Guid iidUnknown = IidUnknown;
        int hr = CoCreateInstance(ref clsid, IntPtr.Zero, 1, ref iidUnknown, out IntPtr automation);
        if (hr < 0 || automation == IntPtr.Zero)
        {
            return $"界面自动化创建失败 0x{hr:X8}";
        }

        try
        {
            DumpDialog(automation);

            var fromPoint = (delegate* unmanaged[Stdcall]<IntPtr, long, out IntPtr, int>)(Slot(automation, 7).ToPointer());
            long packed = (uint)x | ((long)(uint)y << 32);   // POINT 按值传，占一个寄存器
            hr = fromPoint(automation, packed, out IntPtr element);
            if (hr < 0 || element == IntPtr.Zero)
            {
                return $"界面自动化找不到 ({x},{y}) 处的元素 0x{hr:X8}";
            }

            IntPtr walker = IntPtr.Zero;
            var rawWalker = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)(Slot(automation, 16).ToPointer());
            rawWalker(automation, out walker);

            try
            {
                var chain = new StringBuilder();
                IntPtr cur = element;
                bool releaseCurrent = false;
                try
                {
                    // 命中的可能是按钮里的文字，沿父链往上找真正能触发的那个
                    for (int depth = 0; depth < 12 && cur != IntPtr.Zero; depth++)
                    {
                        string desc = Describe(cur);
                        if (chain.Length > 0) chain.Append(" ← ");
                        chain.Append(desc);

                        if (CanInvoke(cur))
                        {
                            int invokeHr = Invoke(cur);
                            return invokeHr >= 0
                                ? $"界面自动化已触发 {desc}"
                                : $"界面自动化触发 {desc} 失败 0x{invokeHr:X8}";
                        }

                        IntPtr next = IntPtr.Zero;
                        if (walker != IntPtr.Zero)
                        {
                            var parent = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, out IntPtr, int>)(Slot(walker, 3).ToPointer());
                            int parentHr = parent(walker, cur, out next);
                            if (parentHr < 0) next = IntPtr.Zero;
                        }

                        if (releaseCurrent) Marshal.Release(cur);
                        cur = next;
                        releaseCurrent = true;
                    }
                }
                finally
                {
                    if (releaseCurrent && cur != IntPtr.Zero) Marshal.Release(cur);
                }

                return $"界面自动化：点中 {chain}，没有可触发的按钮";
            }
            finally
            {
                if (walker != IntPtr.Zero) Marshal.Release(walker);
            }
        }
        finally
        {
            Marshal.Release(automation);
        }
    }

    /// <summary>
    /// 把前台 UAC 窗口里的界面元素列一遍（每条专用线程只列一次），给排查留现场。
    /// </summary>
    private static void DumpDialog(IntPtr automation)
    {
        long version = Volatile.Read(ref _threadVersion);
        if (Interlocked.Exchange(ref _dumpedVersion, (int)version) == (int)version) return;

        try
        {
            IntPtr foreground = GetForegroundWindow();
            if (foreground == IntPtr.Zero) return;

            var fromHandle = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, out IntPtr, int>)(Slot(automation, 6).ToPointer());
            int hr = fromHandle(automation, foreground, out IntPtr root);
            if (hr < 0 || root == IntPtr.Zero)
            {
                Note($"界面自动化：前台窗口 0x{foreground:X} 取不到元素 0x{hr:X8}");
                return;
            }

            try
            {
                var trueCondition = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)(Slot(automation, 21).ToPointer());
                int condHr = trueCondition(automation, out IntPtr condition);
                if (condHr < 0) return;

                try
                {
                    var findAll = (delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr, out IntPtr, int>)(Slot(root, 6).ToPointer());
                    int findHr = findAll(root, TreeScope_Descendants, condition, out IntPtr array);
                    if (findHr < 0 || array == IntPtr.Zero) return;

                    try
                    {
                        var getLength = (delegate* unmanaged[Stdcall]<IntPtr, out int, int>)(Slot(array, 4).ToPointer());
                        int lengthHr = getLength(array, out int length);
                        if (lengthHr < 0) return;

                        var sb = new StringBuilder();
                        var getElement = (delegate* unmanaged[Stdcall]<IntPtr, int, out IntPtr, int>)(Slot(array, 3).ToPointer());
                        int shown = Math.Min(length, 40);
                        for (int i = 0; i < shown; i++)
                        {
                            int elementHr = getElement(array, i, out IntPtr item);
                            if (elementHr < 0 || item == IntPtr.Zero) continue;
                            try
                            {
                                if (sb.Length > 0) sb.Append("；");
                                sb.Append(Describe(item));
                                if (CanInvoke(item)) sb.Append("(可触发)");
                            }
                            finally
                            {
                                Marshal.Release(item);
                            }
                        }

                        Note($"前台窗口 0x{foreground:X} 共 {length} 个界面元素：{sb}");
                    }
                    finally
                    {
                        Marshal.Release(array);
                    }
                }
                finally
                {
                    Marshal.Release(condition);
                }
            }
            finally
            {
                Marshal.Release(root);
            }
        }
        catch (Exception ex)
        {
            Note($"界面自动化枚举元素失败：{ex.GetType().Name} {ex.Message}");
        }
    }
}
