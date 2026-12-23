using System.Runtime.InteropServices;
using LanRemote.Agent.Input.Hid;
using LanRemote.Shared;
using LanRemote.Shared.Video;

namespace LanRemote.Agent.Input;

/// <summary>
/// 通过 SendInput 注入鼠标/键盘事件。
/// 鼠标使用绝对坐标 + VIRTUALDESK，保证多显示器、不同 DPI 下都能落点准确；
/// 键盘使用硬件扫描码（而不是虚拟键），这样 DirectInput / 游戏内也能识别。
/// </summary>
public sealed class InputInjector : IDisposable
{
    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;

    /// <summary>
    /// 打进 dwExtraInfo 的标记：所有本软件注入的事件都带它。
    /// 用途是让"自己注入的事件"可被识别——本地钩子/自动化脚本据此区分真人操作与远控注入，
    /// 也是排查"输入回环"（本地钩子又转发回远端）最直接的证据。
    /// </summary>
    private const uint InjectMarker = 0x4C524D54; // "LRMT"

    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_SCANCODE = 0x0008;

    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_XDOWN = 0x0080;
    private const uint MOUSEEVENTF_XUP = 0x0100;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;
    private const uint MOUSEEVENTF_HWHEEL = 0x1000;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
    private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;

    private const int SM_CXSCREEN = 0;
    private const int SM_CYSCREEN = 1;
    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;

    private const uint XBUTTON1 = 0x0001;
    private const uint XBUTTON2 = 0x0002;

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public UIntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public UIntPtr dwExtraInfo;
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

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT point);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    // 游戏把光标锁进窗口后，GetClipCursor 会返回一块远小于桌面的矩形
    [DllImport("user32.dll")]
    private static extern bool GetClipCursor(out CRECT rect);

    // 全屏游戏还会把光标整个藏起来（HideCursor）——这是"鼠标已被游戏接管"最可靠的信号，
    // 因为全屏时 ClipCursor 的矩形正好等于屏幕，光看矩形是看不出来的。
    [DllImport("user32.dll")]
    private static extern bool GetCursorInfo(ref CURSORINFO info);

    private const int CURSOR_SHOWING = 0x0001;

    // 指针加速（"提高指针精确度"）：发相对位移时必须先关掉，否则 1px 被放大成 2~3px
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(uint action, uint param, int[] data, uint winIni);

    private const uint SPI_GETMOUSE = 0x0003;
    private const uint SPI_SETMOUSE = 0x0004;
    private const uint SPIF_UPDATEINIFILE = 0x01;
    private const uint SPIF_SENDCHANGE = 0x02;

    // ── 点击诊断用 ──
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inheritHandle, uint processId);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int tokenInformationClass,
        out int tokenInformation, int tokenInformationLength, out int returnLength);

    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint TOKEN_QUERY = 0x0008;
    private const int TokenElevation = 20;
    private const uint GA_ROOT = 2;

    /// <summary>
    /// 最近一次"左键按下"注入之后的现场快照：SendInput 的返回值、系统是否真的认为左键按下、
    /// 光标落点、点中的是哪个进程的窗口、那个进程是不是管理员权限。
    /// "点了没反应"只靠控制端日志是查不出来的——必须让被控端自己说话。
    /// </summary>
    public string LastClickDiag { get; private set; } = string.Empty;

    private static string DescribeWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return "无";
        try
        {
            IntPtr root = GetAncestor(hwnd, GA_ROOT);
            if (root == IntPtr.Zero) root = hwnd;
            GetWindowThreadProcessId(root, out uint pid);
            string name = $"pid{pid}";
            try { name = System.Diagnostics.Process.GetProcessById((int)pid).ProcessName; } catch { /* 进程可能已退出 */ }

            return $"{name}({(IsProcessElevated(pid) ? "管理员" : "普通权限")})";
        }
        catch
        {
            return "未知";
        }
    }

    private static bool IsProcessElevated(uint pid)
    {
        if (pid == 0) return false;
        IntPtr process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (process == IntPtr.Zero) return false;
        try
        {
            if (!OpenProcessToken(process, TOKEN_QUERY, out IntPtr token)) return false;
            try
            {
                return GetTokenInformation(token, TokenElevation, out int elevated, sizeof(int), out _)
                       && elevated != 0;
            }
            finally
            {
                CloseHandle(token);
            }
        }
        finally
        {
            CloseHandle(process);
        }
    }

    private string BuildClickDiag(bool sent, int tx, int ty)
    {
        // 安全桌面（UAC 界面）上，专用线程会说明这一下是怎么送进去的：
        // 原生注入被系统接受，或者原生无效、由界面自动化触发了按钮。两种都算点击生效。
        string secure = Desktop.SecureInputAgent.TakeNote();
        bool secureHandled = secure.Contains("已被系统接受", StringComparison.Ordinal)
                             || secure.Contains("已触发", StringComparison.Ordinal);
        if (string.IsNullOrEmpty(secure)) secure = "无";

        // 异步键状态由系统输入线程更新，不是发出后立刻可见：最多等 80 毫秒，避免把"还没来得及记上"误判成没接受。
        bool registered = false;
        for (int wait = 0; wait < 8; wait++)
        {
            if ((GetAsyncKeyState(0x01) & 0x8000) != 0)   // VK_LBUTTON
            {
                registered = true;
                break;
            }

            if (wait < 7) Thread.Sleep(10);
        }

        // 老接口没被系统认到时，用 SendInput 再补同样的一下，并把它的返回值和错误码记下来：
        // 到底是"这一下谁都送不进去"，还是"只有某一条接口送不进去"，要靠这组对照数字才能分清。
        string probe = "未做";
        if (sent && !registered && !secureHandled)
        {
            var down = new INPUT { type = INPUT_MOUSE };
            down.u.mi.dwFlags = MOUSEEVENTF_LEFTDOWN;
            down.u.mi.dwExtraInfo = (UIntPtr)InjectMarker;
            var up = new INPUT { type = INPUT_MOUSE };
            up.u.mi.dwFlags = MOUSEEVENTF_LEFTUP;
            up.u.mi.dwExtraInfo = (UIntPtr)InjectMarker;

            uint retDown = SendInput(1, new[] { down }, Marshal.SizeOf<INPUT>());
            int errDown = retDown == 0 ? Marshal.GetLastWin32Error() : 0;

            bool probeRegistered = false;
            for (int wait = 0; wait < 8; wait++)
            {
                if ((GetAsyncKeyState(0x01) & 0x8000) != 0)
                {
                    probeRegistered = true;
                    break;
                }

                if (wait < 7) Thread.Sleep(10);
            }

            uint retUp = SendInput(1, new[] { up }, Marshal.SizeOf<INPUT>());
            probe = $"返回={retDown}/{retUp} 错误={errDown} 接受={(probeRegistered ? 1 : 0)}";
            if (probeRegistered) registered = true;
        }
        GetCursorPos(out var cur);
        bool onTarget = Math.Abs(cur.X - tx) <= 2 && Math.Abs(cur.Y - ty) <= 2;
        IntPtr under = WindowFromPoint(cur);
        string verdict = secureHandled ? "已被系统接受"
            : !sent ? "系统拒绝了这次注入"
            : !registered ? "系统没有接受左键按下"
            : !onTarget ? "光标没有落到目标位置"
            : "已被系统接受";

        // 按下了却没被系统认到：八成是本线程不在当前输入桌面上（UAC/锁屏切过之后最常见）。
        // 这里主动丢掉绑定记忆，下一条事件会重新 SetThreadDesktop，让它自己恢复。
        if (sent && !registered && !secureHandled)
        {
            Desktop.SecureDesktop.ResetBinding();
        }

        return $"verdict={verdict} sent={(sent ? 1 : 0)} 左键按下={(registered ? 1 : 0)} " +
               $"光标=({cur.X},{cur.Y}) 目标=({tx},{ty}) 点中={DescribeWindow(under)} " +
               $"前台={DescribeWindow(GetForegroundWindow())} " +
               $"桌面={Desktop.SecureDesktop.CurrentName}/线程={Desktop.SecureDesktop.ThreadName()} " +
               $"后端={Backend} " +
               $"安全桌面={secure} " +
               $"SendInput探测={probe} " +
               $"被控端权限={(IsElevated ? "管理员" : "普通权限")} 累计失败={Failures}";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    private struct CRECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    private struct CURSORINFO
    {
        public int cbSize;
        public int flags;
        public IntPtr hCursor;
        public POINT ptScreenPos;
    }

    private readonly object _gate = new();

    // 相对位移注入期间临时关掉的指针加速，记下原值好在会话结束时还原
    private bool _accelOff;
    private int[]? _accelBackup;
    private bool _capturedLogged;

    // ── 内核虚拟 HID（VHF）相关状态 ──
    // 有这个设备时，相对移动/按键/滚轮全部走 HID 报文：事件在 Raw Input 队列里
    // 就是"设备发来的"，游戏（Raw Input / DirectInput）才认。
    private readonly VirtualHidDevice? _hid;
    private readonly byte[] _hidKeys = new byte[6];
    private byte _hidModifiers;
    private byte _hidButtons;
    private bool _hidRelative;
    private int _monitorX;
    private int _monitorY;
    private int _monitorWidth;
    private int _monitorHeight;
    private int _streamWidth;
    private int _streamHeight;
    private int _virtualX;
    private int _virtualY;
    private int _virtualWidth;
    private int _virtualHeight;
    /// <summary>被控端系统缩放百分比（100/125/150…），相对增量按它折算屏幕物理位移。</summary>
    private int _inputDpiPercent = 100;
    /// <summary>相对鼠标对照日志节流时刻（1 秒一条，免得 250Hz 刷爆日志）。</summary>
    private long _lastRelLogTick;

    public InputInjector(MonitorInfo monitor)
    {
        _hid = VirtualHidDevice.TryOpen();
        Log.Info(_hid != null
            ? $"输入后端：内核虚拟 HID（{VirtualHidDevice.DevicePath}）—— 游戏内可用"
            : "输入后端：消息注入（未检测到虚拟 HID 驱动，游戏内键鼠可能无效）");

        _monitorWidth = Math.Max(1, monitor.Width);
        _monitorHeight = Math.Max(1, monitor.Height);
        _streamWidth = _monitorWidth;
        _streamHeight = _monitorHeight;
        SetMonitor(monitor);
    }

    /// <summary>当前实际生效的输入后端：VHID（内核虚拟 HID）或 MSG（mouse_event/keybd_event）。</summary>
    public string Backend => _hid != null ? "VHID" : "MSG";

    /// <summary>虚拟 HID 是否可用（可用时游戏内键鼠才真的进 Raw Input）。</summary>
    public bool HidActive => _hid != null;

    /// <summary>
    /// 显示器/分辨率变了（换屏、改分辨率）：重新取一遍虚拟桌面和显示器原点。
    /// 不刷新的话改完分辨率点哪儿都偏，远处直接点不动。
    /// </summary>
    public void SetMonitor(MonitorInfo monitor)
    {
        _monitorX = monitor.X;
        _monitorY = monitor.Y;
        _monitorWidth = Math.Max(1, monitor.Width);
        _monitorHeight = Math.Max(1, monitor.Height);
        RefreshVirtualDesktop();
    }

    /// <summary>
    /// 告诉注入器"画面流是多少像素"。控制端发来的是流坐标，
    /// 编码缩小过（比如 2560×1600 传成 2304×1440）时这里换算回显示器坐标。
    /// </summary>
    public void SetStreamSize(int width, int height)
    {
        _streamWidth = width > 0 ? width : _monitorWidth;
        _streamHeight = height > 0 ? height : _monitorHeight;
    }

    /// <summary>下发被控端系统缩放百分比（相对增量换算屏幕物理位移用）。</summary>
    public void SetInputDpiPercent(int percent)
    {
        _inputDpiPercent = percent >= 100 ? percent : 100;
    }

    /// <summary>
    /// 远端原生像素增量 → 本机屏幕物理位移。按实际屏尺寸与 DPI 缩放折算
    /// （纯函数 RemoteInputMath.ToScreenPhysical，可单测），并打一条节流对照日志。
    /// </summary>
    private (int Ax, int Ay) ConvertRelativeDelta(int nativeDx, int nativeDy)
    {
        var (ax, ay) = RemoteInputMath.ToScreenPhysical(
            nativeDx, nativeDy,
            _monitorWidth, _monitorHeight,
            _monitorWidth, _monitorHeight,
            _inputDpiPercent);

        long now = Environment.TickCount64;
        if (now - _lastRelLogTick >= 1000)
        {
            _lastRelLogTick = now;
            Log.Info($"[相对鼠标] 增量 dx={nativeDx} dy={nativeDy} → 被控端位移 Δx={ax} Δy={ay}" +
                     $"（DPI={_inputDpiPercent}%，屏={_monitorWidth}×{_monitorHeight}）");
        }

        return (ax, ay);
    }

    private void RefreshVirtualDesktop()
    {
        _virtualX = GetSystemMetrics(SM_XVIRTUALSCREEN);
        _virtualY = GetSystemMetrics(SM_YVIRTUALSCREEN);
        _virtualWidth = Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN));
        _virtualHeight = Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN));
    }

    /// <summary>流像素/归一化比例 → 显示器像素（左上角对齐，边界夹紧）。</summary>
    private (int X, int Y) ToScreen(int streamX, int streamY, bool normalized)
    {
        if (normalized)
        {
            // 0..65535 是"在画面里的位置比例"，不是像素：只跟显示器自己的尺寸有关，
            // 编码缩没缩、控制端窗口多大都不参与，所以任何分辨率组合下落点都一致。
            int nx = Math.Clamp(streamX, 0, 65535);
            int ny = Math.Clamp(streamY, 0, 65535);

            int ax = _monitorX + (int)Math.Round(nx * (double)Math.Max(0, _monitorWidth - 1) / 65535.0);
            int ay = _monitorY + (int)Math.Round(ny * (double)Math.Max(0, _monitorHeight - 1) / 65535.0);

            ax = Math.Clamp(ax, _monitorX, _monitorX + _monitorWidth - 1);
            ay = Math.Clamp(ay, _monitorY, _monitorY + _monitorHeight - 1);
            return (ax, ay);
        }

        int mx = _monitorX + (int)((long)streamX * _monitorWidth / Math.Max(1, _streamWidth));
        int my = _monitorY + (int)((long)streamY * _monitorHeight / Math.Max(1, _streamHeight));

        mx = Math.Clamp(mx, _monitorX, _monitorX + _monitorWidth - 1);
        my = Math.Clamp(my, _monitorY, _monitorY + _monitorHeight - 1);
        return (mx, my);
    }

    private long _geomTick;

    /// <summary>
    /// 改完分辨率后，缓存的显示器尺寸可能比真实桌面晚一拍：这时候按比例换算出来的
    /// 屏幕坐标全偏（表现就是"桌面上能点，程序里点哪都不中"）。这里在每次按键/滚轮前
    /// 顺手读一遍真实桌面尺寸，只认主屏（原点 0,0），不一致就当场纠正。500ms 内只查一次。
    /// </summary>
    private void ResyncGeometry()
    {
        long now = Environment.TickCount64;
        if (now - _geomTick < 500) return;
        _geomTick = now;

        if (_monitorX != 0 || _monitorY != 0) return;   // 非主屏交给 SetMonitor 处理

        int w = GetSystemMetrics(SM_CXSCREEN);
        int h = GetSystemMetrics(SM_CYSCREEN);
        if (w > 0 && h > 0 && (w != _monitorWidth || h != _monitorHeight))
        {
            _monitorWidth = w;
            _monitorHeight = h;
            RefreshVirtualDesktop();
        }
    }

    /// <summary>注入鼠标事件。X/Y 为画面流里的像素坐标。返回是否真的注入成功。</summary>
    public bool InjectMouse(in MouseEvent evt)
    {
        if (evt.Action != MouseAction.Move && evt.Action != MouseAction.MoveRelative) ResyncGeometry();

        // 安全桌面（UAC/登录）：主进程绝不能自己切桌面——一旦切过，整个进程的注入能力
        // 会被永久破坏（UAC 结束也回不来，只有重启 worker 才行，见 SecureDesktop.Ensure 注释）。
        // 所以这里改成起一个一次性子进程去点：它绑 Winlogon、用界面自动化触发按钮，干完就退出。
        if (Desktop.SecureDesktop.IsSecure)
        {
            if (evt.Action == MouseAction.Down && evt.Button == MouseButton.Left && evt.X >= 0 && evt.Y >= 0)
            {
                // 限频 + 异步：助手是一次性进程（单文件启动要解压），连点会堆一堆进程。
                long now = Environment.TickCount64;
                if (now - _lastSecureHelperTick >= 1200)
                {
                    _lastSecureHelperTick = now;
                    try
                    {
                        var (sx0, sy0) = ToScreen(evt.X, evt.Y, evt.Normalized);
                        LastClickDiag = BuildClickDiag(true, sx0, sy0);
                        Task.Run(() => Desktop.SecureInputAgent.RunHelperProcess(sx0, sy0));
                    }
                    catch
                    {
                        // 诊断不能影响注入
                    }
                }
            }

            return true;
        }

        // 兼容旧路：正常情况下 IsSecureDesktopActive 已恒为 false，这里只是兜底。
        if (Desktop.SecureInputAgent.IsSecureDesktopActive() && TryForwardToSecureAgent(evt))
        {
            // 走代理的点击同样留一份现场：专用线程是怎么把这一下送进去的，要原样告诉控制端。
            if (evt.Action == MouseAction.Down && evt.Button == MouseButton.Left && evt.X >= 0 && evt.Y >= 0)
            {
                try
                {
                    var (sx, sy) = ToScreen(evt.X, evt.Y, evt.Normalized);
                    LastClickDiag = BuildClickDiag(true, sx, sy);
                }
                catch
                {
                    // 诊断不能影响注入
                }
            }

            return true;
        }

        // 有虚拟 HID 就先走设备报文；驱动报错/副屏等场景返回 false，下面老路径照旧兜底。
        if (_hid != null)
        {
            try
            {
                if (TryInjectMouseHid(evt)) return true;
            }
            catch (Exception ex)
            {
                Log.Debug($"虚拟 HID 注入失败，回退消息注入：{ex.Message}");
            }
        }

        lock (_gate)
        {
            // 这里刻意不再调 SecureDesktop.Ensure()。
            // 注入线程只要没被 SetThreadDesktop 绑走，就永远待在进程启动时的 Default 桌面上，
            // 而 Default 恰恰就是要注入的那块桌面——根本不需要"切"。
            // 反过来，一旦在 UAC 期间把它绑到 Winlogon，系统回来后它往往就再也切不回来，
            // 之后每一次注入都被拒（错误 5），这就是"UAC 走一次键鼠永久失灵"的来源。
            // 安全桌面那条路已经交给 SecureInputAgent 的专用线程，主线程绝不参与。

            var input = new INPUT { type = INPUT_MOUSE };
            bool reportClick = false;

            switch (evt.Action)
            {
                case MouseAction.Move:
                    return MoveTo(ToScreen(evt.X, evt.Y, evt.Normalized));

                case MouseAction.MoveRelative:
                {
                    // 相对模式永远发真正的相对位移（mouse_event(MOVE)），不再按 IsCursorCaptured 猜：
                    // 3D 游戏/窗口化游戏常靠 Raw Input 读相对移动，但光标不一定隐藏或 ClipCursor，
                    // 之前会被判成"未捕获"而走 SetCursorPos，游戏收不到相对位移，视角完全不跟手；
                    // 而且点击时的绝对定位会把镜头瞬间拽回旧位置。相对位移单位是物理鼠标计数，与系统 DPI 无关。
                    var (ax, ay) = ConvertRelativeDelta(evt.X, evt.Y);
                    if (ax == 0 && ay == 0) return true;

                    EnsureAccelOff();
                    input.u.mi.dx = ax;
                    input.u.mi.dy = ay;
                    input.u.mi.dwFlags = MOUSEEVENTF_MOVE;
                    break;
                }

                case MouseAction.Down:
                case MouseAction.Up:
                    // X/Y 传负数 = 只抬按键不动光标（清理残留按下状态时用）
                    if (evt.X >= 0 && evt.Y >= 0 && !IsCursorCaptured())
                    {
                        // 先把光标挪到位、再单独发按键：
                        // 以前把 MOVE 和 LEFTDOWN 合在同一条 SendInput 里，应用是在"光标还没更新"的
                        // 那一刻收到 WM_LBUTTONDOWN 的（lParam 用旧坐标、命中测试也按旧位置），
                        // 表现就是"桌面上能点、程序里点不动/点错行"。
                        //
                        // 注意：这里绝不能因为"挪得不到位"就把按键丢掉。绝对坐标注入本身有 ±1px
                        // 的量化误差，一旦拿"完全相等"当条件，绝大多数点击会被直接吞掉——
                        // 用户看到的就是"鼠标能动，但点、右击、滚轮全失效"。宁可在错一点的位置点上，
                        // 也不能不点。
                        var (tx, ty) = ToScreen(evt.X, evt.Y, evt.Normalized);
                        MoveTo((tx, ty));

                        if (!GetCursorPos(out var curPos)
                            || Math.Abs(curPos.X - tx) > 2 || Math.Abs(curPos.Y - ty) > 2)
                        {
                            SetCursorPos(tx, ty);
                        }
                    }

                    ApplyButton(ref input, evt.Button, evt.Action == MouseAction.Down);
                    reportClick = evt.Action == MouseAction.Down && evt.Button == MouseButton.Left && evt.X >= 0 && evt.Y >= 0;
                    break;

                case MouseAction.Wheel:
                case MouseAction.HWheel:
                    if (evt.X >= 0 && evt.Y >= 0) MoveTo(ToScreen(evt.X, evt.Y, evt.Normalized));
                    input.u.mi.dwFlags = evt.Action == MouseAction.Wheel ? MOUSEEVENTF_WHEEL : MOUSEEVENTF_HWHEEL;
                    input.u.mi.mouseData = unchecked((uint)evt.Delta);
                    break;
            }

            bool sent = Send(ref input);

            // 左键按下留一份现场：到底是"注入成功但应用没理"，还是"根本没被系统接受"
            if (reportClick)
            {
                try
                {
                    var (dx, dy) = ToScreen(evt.X, evt.Y, evt.Normalized);
                    LastClickDiag = BuildClickDiag(sent, dx, dy);
                }
                catch
                {
                    // 诊断不能影响注入
                }
            }

            return sent;
        }
    }

    /// <summary>只移动光标（单独一次 SendInput，保证后续按键看到的是新位置）。</summary>
    private bool MoveTo((int X, int Y) target)
    {
        RefreshVirtualDesktop();

        var move = new INPUT { type = INPUT_MOUSE };
        MoveAbsolute(ref move, target.X, target.Y);

        bool ok = Send(ref move);

        // 注入后核对一次真实落点：对不上说明被系统改写了（DPI/边界/权限），补一次 SetCursorPos
        if (GetCursorPos(out var now) && (now.X != target.X || now.Y != target.Y))
        {
            SetCursorPos(target.X, target.Y);
        }

        return ok;
    }

    /// <summary>注入键盘事件（扫描码级）。返回是否真的注入成功。</summary>
    /// <summary>
    /// 把鼠标事件翻译成安全桌面代理的指令。返回 false = 代理不在，
    /// 调用方回退到本地注入（本地注入在安全桌面上是无效的，但至少不会丢事件）。
    /// </summary>
    private bool TryForwardToSecureAgent(in MouseEvent evt)
    {
        switch (evt.Action)
        {
            case MouseAction.Move:
            {
                var (tx, ty) = ToScreen(evt.X, evt.Y, evt.Normalized);
                return Desktop.SecureInputAgent.TrySend($"MA {tx} {ty}");
            }

            case MouseAction.MoveRelative:
            {
                var (ax, ay) = ConvertRelativeDelta(evt.X, evt.Y);
                return Desktop.SecureInputAgent.TrySend($"MM {ax} {ay}");
            }

            case MouseAction.Down:
            case MouseAction.Up:
            {
                // 先在安全桌面上把光标挪到按钮上，再点：UAC 框的命中测试看的是光标位置
                if (evt.X >= 0 && evt.Y >= 0)
                {
                    var (tx, ty) = ToScreen(evt.X, evt.Y, evt.Normalized);
                    if (!Desktop.SecureInputAgent.TrySend($"MA {tx} {ty}")) return false;
                }

                string prefix = evt.Action == MouseAction.Down ? "MD" : "MU";
                return Desktop.SecureInputAgent.TrySend($"{prefix} {ButtonName(evt.Button)}");
            }

            case MouseAction.Wheel:
                return Desktop.SecureInputAgent.TrySend($"MW {evt.Delta}");

            case MouseAction.HWheel:
                return Desktop.SecureInputAgent.TrySend($"MH {evt.Delta}");

            default:
                return false;
        }
    }

    private static string ButtonName(MouseButton button) => button switch
    {
        MouseButton.Right => "r",
        MouseButton.Middle => "m",
        MouseButton.X1 => "x1",
        MouseButton.X2 => "x2",
        _ => "l",
    };

    public bool InjectKey(in KeyEvent evt)
    {
        // 静音锁生效期间直接吞掉远端发来的音量键：Windows 收到 VK_VOLUME_UP / MUTE 会先解除静音再出声，
        // 等 MuteLatch 的 CoreAudio 回调再按回去已经晚了一两帧，大音量下能听到极短漏音。
        // 在注入前拦掉就不存在“先取消静音”这一步；扫描码 Set1：E0 20 静音 / E0 2E 音量- / E0 30 音量+。
        if (Audio.MuteLatch.Active && evt.Extended && evt.ScanCode is 0x20 or 0x2E or 0x30)
        {
            long n = Interlocked.Increment(ref _muteKeysSwallowed);
            long now = Environment.TickCount64;
            if (now - _lastMuteKeyLogTick >= 1000)
            {
                _lastMuteKeyLogTick = now;
                Log.Info($"[静音锁] 已拦截远端音量键（累计 {n} 次），静音期间不会被音量键取消静音");
            }
            return true;
        }

        // UAC / 登录界面：只有跑在 Winlogon 桌面上的代理进程能被系统接受，
        // 本进程（在 default 桌面出生）怎么切线程桌面都点不动。
        if (Desktop.SecureInputAgent.IsSecureDesktopActive()
            && Desktop.SecureInputAgent.TrySend($"K{(evt.Down ? "D" : "U")} {evt.ScanCode} {(evt.Extended ? 1 : 0)}"))
        {
            return true;
        }

        if (_hid != null)
        {
            try
            {
                if (TryInjectKeyHid(evt)) return true;
            }
            catch (Exception ex)
            {
                Log.Debug($"虚拟 HID 键盘注入失败，回退消息注入：{ex.Message}");
            }
        }

        lock (_gate)
        {
            Desktop.SecureDesktop.Ensure();

            var input = new INPUT { type = INPUT_KEYBOARD };
            uint flags = KEYEVENTF_SCANCODE;
            if (evt.Extended) flags |= KEYEVENTF_EXTENDEDKEY;
            if (!evt.Down) flags |= KEYEVENTF_KEYUP;

            input.u.ki.wVk = 0;
            input.u.ki.wScan = (ushort)evt.ScanCode;
            input.u.ki.dwFlags = flags;
            return Send(ref input);
        }
    }

    /// <summary>
    /// 强制抬起所有修饰键。会话开始/结束时各做一次：
    /// 上一次会话崩了、或者控制端自己没发 key-up 就断开，被控端就会留着一个"幽灵按下"的
    /// Ctrl/Shift/Alt/Win —— 用户看到的是"没按过 Alt 却一直长按"，所有组合键全乱。
    /// 这些键此刻没按下时补发 key-up 是安全的，系统会直接忽略。
    /// </summary>
    public void ReleaseSystemModifiers()
    {
        // 扫描码：LShift 0x2A / RShift 0x36 / LCtrl 0x1D / LAlt 0x38 / LWin 0x5B / RWin 0x5C
        // HID 后端自己维护按键状态：不清空就会留下"幽灵按住"的修饰键/按键
        if (_hid != null)
        {
            lock (_gate)
            {
                Array.Clear(_hidKeys);
                _hidModifiers = 0;
                _hidButtons = 0;

                _hid.KeyReport(0, _hidKeys);
                _hid.MouseRelative(0, 0, 0, 0, 0);

                if (_monitorX == 0 && _monitorY == 0 && GetCursorPos(out var cur))
                {
                    _hid.MouseAbsolute(0,
                        ToHidAxis(cur.X - _monitorX, _monitorWidth),
                        ToHidAxis(cur.Y - _monitorY, _monitorHeight), 0, 0);
                }
            }
        }

        ReadOnlySpan<ushort> plain = stackalloc ushort[] { 0x2A, 0x36, 0x1D, 0x38 };
        ReadOnlySpan<ushort> extended = stackalloc ushort[] { 0x1D, 0x38, 0x5B, 0x5C };

        lock (_gate)
        {
            foreach (ushort scan in plain)
            {
                var input = new INPUT { type = INPUT_KEYBOARD };
                input.u.ki.wScan = scan;
                input.u.ki.dwFlags = KEYEVENTF_SCANCODE | KEYEVENTF_KEYUP;
                Send(ref input);
            }

            foreach (ushort scan in extended)
            {
                var input = new INPUT { type = INPUT_KEYBOARD };
                input.u.ki.wScan = scan;
                input.u.ki.dwFlags = KEYEVENTF_SCANCODE | KEYEVENTF_EXTENDEDKEY | KEYEVENTF_KEYUP;
                Send(ref input);
            }
        }
    }

    /// <summary>
    /// 退出相对模式 / 切回绝对时的远端鼠标全抬：三键 + 侧键幂等抬起，并复位相对设备状态位。
    /// 重复 up 对系统与 HID 都是幂等（没按下时补发 up 会被直接忽略）；修饰键另由
    /// <see cref="ReleaseSystemModifiers"/> 覆盖。对应故障：退出相对后远端鼠标/视角卡住、按键残留。
    /// </summary>
    public void ReleaseRemoteButtons()
    {
        lock (_gate)
        {
            _hidRelative = false;
            _hidButtons = 0;

            if (_hid != null)
            {
                try { _hid.MouseRelative(0, 0, 0, 0, 0); } catch { /* 设备已关闭 */ }
            }

            // MSG 后端：只发按键 up，不动光标（dx/dy=0），避免把光标甩到别处。
            SendMouseUp(MOUSEEVENTF_LEFTUP);
            SendMouseUp(MOUSEEVENTF_RIGHTUP);
            SendMouseUp(MOUSEEVENTF_MIDDLEUP);
            SendMouseUp(MOUSEEVENTF_XUP, XBUTTON1);
            SendMouseUp(MOUSEEVENTF_XUP, XBUTTON2);
        }
    }

    private static void SendMouseUp(uint flag, uint xbutton = 0)
    {
        var input = new INPUT { type = INPUT_MOUSE };
        input.u.mi.dwFlags = flag;
        if (xbutton != 0) input.u.mi.mouseData = xbutton;
        Send(ref input);
    }

    /// <summary>会话结束/重建管线时释放虚拟 HID 句柄（句柄不关的话每开一次会话就漏一个）。</summary>
    public void Dispose()
    {
        RestoreAccel();
        _hid?.Dispose();
    }

    /// <summary>
    /// 鼠标是否已经被某个程序"接管"（典型就是游戏）。
    /// 两个信号任一成立就算：
    /// 1) 光标被 ClipCursor 夹在一块比桌面小的矩形里（窗口化游戏、准星锁定）；
    /// 2) 光标被隐藏（全屏游戏 HideCursor）——全屏时 ClipCursor 恰好等于整屏，只能靠这个认出来。
    /// 这俩成立时，SetCursorPos 搬光标对目标程序毫无意义，必须发真相对位移。
    /// </summary>
    private bool IsCursorCaptured()
    {
        RefreshVirtualDesktop();

        bool clipSmall = false;
        if (GetClipCursor(out var clip))
        {
            int w = clip.Right - clip.Left;
            int h = clip.Bottom - clip.Top;
            // 留 4px 容差：主屏边界、任务栏这类正常裁剪不算捕获
            clipSmall = w > 0 && h > 0 && (w < _virtualWidth - 4 || h < _virtualHeight - 4);
        }

        bool hidden = false;
        var ci = new CURSORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<CURSORINFO>() };
        if (GetCursorInfo(ref ci))
        {
            hidden = (ci.flags & CURSOR_SHOWING) == 0;
        }

        bool captured = clipSmall || hidden;

        if (captured && !_capturedLogged)
        {
            _capturedLogged = true;
            Log.Info($"[鼠标] 鼠标已被目标程序接管（光标被裁剪={clipSmall}，光标隐藏={hidden}）→ 改发相对位移");
        }
        else if (!captured)
        {
            _capturedLogged = false;
        }

        return captured;
    }

    /// <summary>关掉指针加速（"提高指针精确度"），让相对位移 1:1 进去。</summary>
    private void EnsureAccelOff()
    {
        if (_accelOff) return;

        try
        {
            var cur = new int[3];
            if (!SystemParametersInfo(SPI_GETMOUSE, 0, cur, 0)) return;

            _accelBackup = cur;
            if (SystemParametersInfo(SPI_SETMOUSE, 0, new[] { 0, 0, 0 }, SPIF_UPDATEINIFILE | SPIF_SENDCHANGE))
            {
                _accelOff = true;
                Log.Info($"[鼠标] 已临时关闭指针加速（原值 {cur[0]},{cur[1]},{cur[2]}），相对位移按 1:1 注入");
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"[鼠标] 关闭指针加速失败：{ex.Message}");
        }
    }

    /// <summary>还原指针加速设置（会话结束调用，避免把被控机用户自己的设置改掉）。</summary>
    private void RestoreAccel()
    {
        if (!_accelOff || _accelBackup == null) return;

        try
        {
            if (SystemParametersInfo(SPI_SETMOUSE, 0, _accelBackup, SPIF_UPDATEINIFILE | SPIF_SENDCHANGE))
            {
                Log.Info("[鼠标] 已还原指针加速设置");
                _accelOff = false;
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"[鼠标] 还原指针加速失败：{ex.Message}");
        }
    }

    private void MoveAbsolute(ref INPUT input, int screenX, int screenY)
    {
        // 归一化到虚拟桌面 0..65535
        int relX = screenX - _virtualX;
        int relY = screenY - _virtualY;

        int nx = (int)(relX * 65535.0 / Math.Max(1, _virtualWidth - 1));
        int ny = (int)(relY * 65535.0 / Math.Max(1, _virtualHeight - 1));

        input.u.mi.dx = Math.Clamp(nx, 0, 65535);
        input.u.mi.dy = Math.Clamp(ny, 0, 65535);
        input.u.mi.dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK;
    }

    /// <summary>显示器像素 → HID 绝对坐标 0..32767（只对主显示器有效）。</summary>
    private static int ToHidAxis(int value, int size)
    {
        if (size <= 1) return 0;
        long scaled = (long)value * 32767 / (size - 1);
        return (int)Math.Clamp(scaled, 0, 32767);
    }

    /// <summary>按键状态位（相对/绝对鼠标报文共用同一份状态）。</summary>
    private void SetHidButton(MouseButton button, bool down)
    {
        byte bit = button switch
        {
            MouseButton.Left => 0x01,
            MouseButton.Right => 0x02,
            MouseButton.Middle => 0x04,
            MouseButton.X1 => 0x08,
            MouseButton.X2 => 0x10,
            _ => 0x00,
        };

        if (bit == 0) return;
        _hidButtons = down ? (byte)(_hidButtons | bit) : (byte)(_hidButtons & ~bit);
    }

    /// <summary>
    /// 走内核虚拟 HID 的鼠标注入。返回 false = 这条事件不适合 HID（比如副屏的绝对定位），
    /// 由调用方回退到 mouse_event 路径。
    ///
    /// 关键差别就在 MoveRelative：以前是"读光标 + 加位移 + SetCursorPos"，
    /// 那只是把光标搬到别处，系统里根本不存在"鼠标移动了多少"这个事实，
    /// 所以游戏读 Raw Input 时永远是 0 增量 —— 视角纹丝不动。现在发的是
    /// int16 位移的设备报文，游戏读到的就是"鼠标真的甩了这么多"。
    /// </summary>
    private bool TryInjectMouseHid(in MouseEvent evt)
    {
        var hid = _hid;
        if (hid == null) return false;

        Desktop.SecureDesktop.Ensure();

        lock (_gate)
        {
            switch (evt.Action)
            {
                case MouseAction.Move:
                {
                    // 绝对 HID 报文只覆盖主显示器（Windows 没有多屏绝对坐标的概念），
                    // 副屏继续走原来的 MOUSEEVENTF_VIRTUALDESK 路径。
                    // 从相对迁回绝对：先把相对设备的按键位清成 0，避免相对模式残留的按键/视角状态带到绝对定位。
                    if (_hidRelative) hid.MouseRelative(0, 0, 0, 0, 0);
                    _hidRelative = false;
                    _hidButtons = 0;
                    if (_monitorX != 0 || _monitorY != 0) return false;

                    var (x, y) = ToScreen(evt.X, evt.Y, evt.Normalized);
                    return hid.MouseAbsolute(_hidButtons,
                        ToHidAxis(x - _monitorX, _monitorWidth),
                        ToHidAxis(y - _monitorY, _monitorHeight), 0, 0);
                }

                case MouseAction.MoveRelative:
                {
                    _hidRelative = true;

                    // 原生像素增量按本机 DPI 缩放/屏尺寸折算后再作为 HID 设备报文位移上报
                    var (ax, ay) = ConvertRelativeDelta(evt.X, evt.Y);
                    int dx = Math.Clamp(ax, -32767, 32767);
                    int dy = Math.Clamp(ay, -32767, 32767);
                    if (dx == 0 && dy == 0) return true;

                    return hid.MouseRelative(_hidButtons, dx, dy, 0, 0);
                }

                case MouseAction.Down:
                case MouseAction.Up:
                {
                    bool down = evt.Action == MouseAction.Down;

                    if (_hidRelative || (evt.X < 0 && evt.Y < 0))
                    {
                        _hidRelative = true;
                        // 相对模式下光标被游戏锁在窗口中心：按键/滚轮必须由同一台相对设备发。
                        // 混用绝对设备会把光标拽到别处，点击就落到游戏窗口外了。
                        SetHidButton(evt.Button, down);
                        bool okRel = hid.MouseRelative(_hidButtons, 0, 0, 0, 0);

                        if (down && evt.Button == MouseButton.Left)
                        {
                            LastClickDiag = $"verdict={(okRel ? "已由虚拟 HID 上报（相对）" : "HID 报文被退回")} " +
                                            $"后端=VHID 左键按下=1 报文/{hid.Sent} 失败/{hid.Failed}";
                        }

                        return okRel;
                    }

                    if (_monitorX != 0 || _monitorY != 0) return false;

                    int ax, ay;
                    bool reposition = evt.X >= 0 && evt.Y >= 0;

                    if (reposition)
                    {
                        var (tx, ty) = ToScreen(evt.X, evt.Y, evt.Normalized);
                        ax = ToHidAxis(tx - _monitorX, _monitorWidth);
                        ay = ToHidAxis(ty - _monitorY, _monitorHeight);
                        // 先定位、再按键：同一条报文里既移动又按下，
                        // 应用会拿旧坐标做命中测试（桌面上"点了没反应"的老坑）
                        hid.MouseAbsolute(_hidButtons, ax, ay, 0, 0);
                    }
                    else
                    {
                        if (!GetCursorPos(out var cur)) return false;
                        ax = ToHidAxis(cur.X - _monitorX, _monitorWidth);
                        ay = ToHidAxis(cur.Y - _monitorY, _monitorHeight);
                    }

                    SetHidButton(evt.Button, down);
                    bool okAbs = hid.MouseAbsolute(_hidButtons, ax, ay, 0, 0);

                    if (down && evt.Button == MouseButton.Left)
                    {
                        LastClickDiag = $"verdict={(okAbs ? "已由虚拟 HID 上报" : "HID 报文被退回")} " +
                                        $"后端=VHID 左键按下=1 光标=({ax},{ay}) " +
                                        $"报文/{hid.Sent} 失败/{hid.Failed}";
                    }

                    return okAbs;
                }

                case MouseAction.Wheel:
                case MouseAction.HWheel:
                {
                    // 控制端发的是 Windows 的 120 一档，HID 滚轮是"格"
                    int detents = (int)Math.Round(evt.Delta / 120.0);
                    if (detents == 0) return true;

                    int wheel = evt.Action == MouseAction.Wheel ? detents : 0;
                    int hwheel = evt.Action == MouseAction.HWheel ? detents : 0;

                    if (_hidRelative || (evt.X < 0 && evt.Y < 0))
                    {
                        _hidRelative = true;
                        return hid.MouseRelative(_hidButtons, 0, 0, wheel, hwheel);
                    }
                    if (_monitorX != 0 || _monitorY != 0) return false;
                    if (!GetCursorPos(out var p)) return false;

                    return hid.MouseAbsolute(_hidButtons,
                        ToHidAxis(p.X - _monitorX, _monitorWidth),
                        ToHidAxis(p.Y - _monitorY, _monitorHeight), wheel, hwheel);
                }

                default:
                    return false;
            }
        }
    }

    /// <summary>
    /// 走内核虚拟 HID 的键盘注入（扫描码 → HID 用法号）。
    /// 修饰键单独进位图，普通键最多 6 键同时按下；第 7 个键丢掉但不打乱已有按键。
    /// </summary>
    private bool TryInjectKeyHid(in KeyEvent evt)
    {
        var hid = _hid;
        if (hid == null) return false;

        if (!HidKeyMap.TryMap(evt.ScanCode, evt.Extended, out byte usage))
        {
            return false;   // 表里没有的键（多媒体键等）：交给老路径
        }

        Desktop.SecureDesktop.Ensure();

        lock (_gate)
        {
            if (HidKeyMap.IsModifier(usage))
            {
                byte bit = HidKeyMap.ModifierBit(usage);
                _hidModifiers = evt.Down ? (byte)(_hidModifiers | bit) : (byte)(_hidModifiers & ~bit);
                return hid.KeyReport(_hidModifiers, _hidKeys);
            }

            int index = Array.IndexOf(_hidKeys, usage);

            if (evt.Down)
            {
                if (index >= 0) return true;   // 已经在按：系统自己会发重复键

                int free = Array.IndexOf(_hidKeys, (byte)0);
                if (free < 0) return true;     // 6 键占满：丢弃这一个，别搅乱其他键
                _hidKeys[free] = usage;
            }
            else
            {
                if (index < 0) return true;
                _hidKeys[index] = 0;
            }

            return hid.KeyReport(_hidModifiers, _hidKeys);
        }
    }

    private static void ApplyButton(ref INPUT input, MouseButton button, bool down)
    {
        switch (button)
        {
            case MouseButton.Left:
                input.u.mi.dwFlags |= down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP;
                break;
            case MouseButton.Right:
                input.u.mi.dwFlags |= down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP;
                break;
            case MouseButton.Middle:
                input.u.mi.dwFlags |= down ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP;
                break;
            case MouseButton.X1:
                input.u.mi.dwFlags |= down ? MOUSEEVENTF_XDOWN : MOUSEEVENTF_XUP;
                input.u.mi.mouseData = XBUTTON1;
                break;
            case MouseButton.X2:
                input.u.mi.dwFlags |= down ? MOUSEEVENTF_XDOWN : MOUSEEVENTF_XUP;
                input.u.mi.mouseData = XBUTTON2;
                break;
        }
    }

    /// <summary>
    /// 真正把事件送进系统。
    ///
    /// 这里刻意不走 SendInput，走的是老的 mouse_event / keybd_event。
    /// 原因是被控机实测（MENGYAN 2026-12-10 20:10，全屏靶子窗口）：
    ///   SendInput 左键   → 返回 2，窗口收不到
    ///   mouse_event 左键 → 窗口收到
    ///   SendInput 按键   → 返回 2，窗口收不到
    ///   keybd_event 按键 → 窗口收到
    /// 机器上装着火绒（HipsMain/HipsTray + sysdiag/hrdevmon 驱动），它的 HIPS 会给 SendInput
    /// 下一个用户态钩子做"防模拟输入"——API 返回成功、事件被丢掉，调用方完全无感。
    /// 表现就是"鼠标能移、点了没反应，键盘一个字打不出来"，与坐标、分辨率、游戏都无关。
    /// 老 API 走的是同一条内核注入路径，但绕开了这个钩子，功能完全等价。
    /// </summary>
    private static bool Send(ref INPUT input)
    {
        // 不发 Ensure：注入线程天生就在 Default 桌面上，切桌面只会把它绑死到别处。
        // 见 InjectMouse 里那段说明。

        // 给注入打上标记：本地钩子据此能认出这是远控注入而不是真人按键
        // 键盘/鼠标走各自联合体字段，别拿 mi 的偏移去写键盘（会写坏 dwExtraInfo）
        if (input.type == INPUT_KEYBOARD) input.u.ki.dwExtraInfo = (UIntPtr)InjectMarker;
        else input.u.mi.dwExtraInfo = (UIntPtr)InjectMarker;

        try
        {
            // mouse_event / keybd_event 是 void，只能靠 LastError 判断有没有真的被拒。
            // 不清零的话会读到上一个无关调用的错误码，把"成功"误判成"失败"。
            Marshal.SetLastPInvokeError(0);
            if (input.type == INPUT_MOUSE)
            {
                mouse_event(input.u.mi.dwFlags, input.u.mi.dx, input.u.mi.dy,
                    input.u.mi.mouseData, (UIntPtr)InjectMarker);
            }
            else
            {
                keybd_event((byte)input.u.ki.wVk, (byte)input.u.ki.wScan,
                    input.u.ki.dwFlags, (UIntPtr)InjectMarker);
            }

            int err = Marshal.GetLastPInvokeError();
            if (err != 0)
            {
                _lastError = err;
                Interlocked.Increment(ref _failures);

                long now = Environment.TickCount64;
                if (now - _lastSendFailLog >= 3000)
                {
                    _lastSendFailLog = now;
                    Log.Warn($"注入被系统拒绝：错误 {err}（{DescribeError(err)}），" +
                             $"桌面={Desktop.SecureDesktop.CurrentName}，" +
                             $"线程桌面={Desktop.SecureDesktop.ThreadName()}，" +
                             $"后端=MSG，{(err == 5 ? "通常是完整性级别不够（UIPI）或桌面没切过去" : "见错误码")}");
                }

                // 拒绝之后不要再相信"我已经绑好了"：UAC 走过一圈再回来，
                // 线程很可能还留在安全桌面上，强制下一次重绑。
                Desktop.SecureDesktop.ResetBinding();
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _failures);
            Log.Debug($"注入异常：{ex.Message}");
            return false;
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern void mouse_event(uint dwFlags, int dx, int dy, uint dwData, UIntPtr dwExtraInfo);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    private static long _failures;
    private static long _muteKeysSwallowed;
    private static long _lastMuteKeyLogTick;
    private static int _lastError;
    private static long _lastSendFailLog;

    /// <summary>上次拉起安全桌面助手的时刻（限频，避免连点堆出几十个进程）。</summary>
    private static long _lastSecureHelperTick;

    /// <summary>把常见 Win32 错误码翻成一句人话，省得每次都要去查。</summary>
    private static string DescribeError(int err) => err switch
    {
        5 => "拒绝访问",
        8 => "内存不足",
        87 => "参数无效",
        1400 => "句柄无效",
        170 => "资源忙（线程已绑在别的桌面）",
        _ => "未知",
    };

    /// <summary>注入被系统拒绝的累计次数（UIPI 拦截最常见）。</summary>
    public static long Failures => Interlocked.Read(ref _failures);

    /// <summary>最近一次失败的 Win32 错误码，0 表示没失败过。</summary>
    public static int LastError => _lastError;

    /// <summary>本进程是否以管理员身份运行（决定能不能把事件注入到提权窗口）。</summary>
    public static bool IsElevated
    {
        get
        {
            try
            {
                using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
                var principal = new System.Security.Principal.WindowsPrincipal(identity);
                return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }
    }
}
