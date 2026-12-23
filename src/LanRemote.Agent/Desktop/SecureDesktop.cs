using System.Runtime.InteropServices;
using System.Text;
using LanRemote.Shared;

namespace LanRemote.Agent.Desktop;

/// <summary>
/// 跟踪并绑定"当前输入桌面"。
///
/// 背景：UAC 确认框、登录界面、锁屏这些界面不在普通桌面（Default）上，而在
/// 独立的安全桌面（Winlogon）上。进程只有把自己所在线程的桌面切过去，
/// 才能抓到那块画面、才发得出鼠标键盘。
///
/// 能切的前提是权限足够：普通权限（Medium）对 Winlogon 桌面一律 ACCESS_DENIED，
/// 只有 SYSTEM（本地系统服务）或同等级才拿得到句柄。所以这套东西配合
/// AgentService 使用——服务以 LocalSystem 起一个会话内 worker，worker 才有权限。
///
/// 用法：
///   - 抓屏线程：每帧 Capture() 前调 Ensure()
///   - 注入线程：每次注入前调 Ensure()
///   - 其它线程：靠 Version 变化决定要不要重建管线（DXGI 在安全桌面上不可用）
/// </summary>
public static class SecureDesktop
{
    private const uint DESKTOP_READOBJECTS = 0x0001;
    private const uint DESKTOP_ENUMERATE = 0x0040;
    private const uint DESKTOP_WRITEOBJECTS = 0x0080;
    private const uint DESKTOP_SWITCHDESKTOP = 0x0100;

    private const uint ACCESS = DESKTOP_READOBJECTS | DESKTOP_ENUMERATE
                                 | DESKTOP_WRITEOBJECTS | DESKTOP_SWITCHDESKTOP;

    private const int UOI_NAME = 2;
    private const int UOI_FLAGS = 1;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseDesktop(IntPtr desktop);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetThreadDesktop(IntPtr desktop);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetThreadDesktop(uint threadId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformationW(IntPtr obj, int index, StringBuilder info, int length, out int needed);

    [DllImport("user32.dll")]
    private static extern IntPtr GetProcessWindowStation();

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    [DllImport("kernel32.dll")]
    private static extern bool ProcessIdToSessionId(uint pid, out uint sessionId);

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    private static readonly object Gate = new();
    private static IntPtr _handle = IntPtr.Zero;
    private static string _name = "Default";
    private static long _version;
    private static bool _deniedLogged;
    private static long _lastBindFailLog;
    private static Thread? _watcher;
    private static int _selfCorrect;          // 误判自纠次数（只用于日志）
    private static string _lastDiag = string.Empty;

    [ThreadStatic] private static IntPtr _bound;

    /// <summary>当前输入桌面的名字：Default / Winlogon / 其它。</summary>
    public static string CurrentName => Volatile.Read(ref _name);

    /// <summary>安全桌面（UAC、登录、锁屏）当前是否在前台。</summary>
    public static bool IsSecure
    {
        get
        {
            string n = CurrentName;
            return !string.Equals(n, "Default", StringComparison.OrdinalIgnoreCase) && n != Unknown;
        }
    }

    /// <summary>桌面切换计数：抓屏侧据此判断要不要重建管线。</summary>
    public static long Version => Interlocked.Read(ref _version);

    /// <summary>最近一次桌面判定的依据（窗口站/会话号/前台桌面/explorer/LogonUI），排障用。</summary>
    public static string LastDiagnosis => _lastDiag;

    /// <summary>误判自纠次数（OpenInputDesktop 报了非 Default 但交叉验证为误报的次数）。</summary>
    public static int SelfCorrectCount => _selfCorrect;

    public const string Unknown = "未知桌面";

    /// <summary>启动后台看护线程（幂等，重复调用无副作用）。</summary>
    public static void StartWatcher()
    {
        lock (Gate)
        {
            if (_watcher != null) return;
            _watcher = new Thread(WatchLoop)
            {
                IsBackground = true,
                Name = "secure-desktop",
            };
            _watcher.Start();
        }
    }

    private static void WatchLoop()
    {
        while (true)
        {
            try
            {
                Poll();
            }
            catch
            {
                // 看护线程绝不能因为一次异常就停掉
            }

            Thread.Sleep(400);
        }
    }

    public static void Poll()
    {
        IntPtr handle = OpenInputDesktop(0, false, ACCESS);
        if (handle == IntPtr.Zero)
        {
            // 拿不到句柄：说明前台切到了我们没权限的桌面（普通权限进程遇到 UAC 就是这样）。
            // 这时绝不能仍然对外宣称"在 Default"，否则抓屏会拿灰屏、注入会被静默丢弃，
            // 看起来就像"断链"。这里显式标成未知桌面，让上层走 GDI 并打日志。
            int err = Marshal.GetLastWin32Error();
            if (!_deniedLogged)
            {
                _deniedLogged = true;
                if (IsElevated())
                {
                    Log.Warn($"打开输入桌面失败（错误 {err}）：前台可能是安全桌面且本进程无 SYSTEM 权限");
                }
                else
                {
                    Log.Warn($"打开输入桌面失败（错误 {err}）：本进程是普通权限，遇到 UAC/锁屏会抓不到也点不动；" +
                             "请用 --install 装成系统服务运行");
                }
            }

            SetState(IntPtr.Zero, Unknown);
            return;
        }

        _deniedLogged = false;
        string name = NameOf(handle);

        // 2026-12-18 现场：agent.log 反复打「输入桌面切换为「Winlogon」（安全桌面，抓屏走 GDI，注入需 SYSTEM 权限）」，
        // 但那一刻 quser 显示 23108 在 console 会话 6 Active、explorer 在跑、没有 LogonUI —— 明明是普通桌面。
        // 一旦程序按"安全桌面"去走 GDI 抓屏 + SYSTEM 注入分支，键鼠必然全废（这就是"键鼠完全不可控"的真因）。
        // 所以名字不能单靠 OpenInputDesktop 一个信号，必须拿"前台窗口所在桌面 / 窗口站 / 会话号 / 有没有人登录"
        // 交叉验证；判成误报就自纠回 Default，并把判断依据一次性打到日志里。
        if (!string.Equals(name, "Default", StringComparison.OrdinalIgnoreCase) && name != Unknown)
        {
            string verdict = DiagnoseSecure(name);
            if (verdict.StartsWith("MISJUDGE", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _selfCorrect);
                _lastDiag = verdict;
                Log.Warn("[桌面] 误判自纠：" + verdict + $"（累计 {_selfCorrect} 次）");
                CloseDesktop(handle);
                SetState(IntPtr.Zero, "Default");
                return;
            }

            _lastDiag = verdict;
            Log.Warn("[桌面] 确认安全桌面：" + verdict);
        }

        SetState(handle, name);
    }

    /// <summary>
    /// 交叉验证 OpenInputDesktop 报出来的桌面名到底可不可信。
    /// 返回 "MISJUDGE ..." 表示判定为误报（调用方按 Default 处理），否则返回判定依据供日志留痕。
    ///
    /// 判据（任何一个成立就认定误报）：
    ///   ① 前台窗口所在线程的桌面是 Default —— 用户正在点的就是普通桌面，不可能是安全桌面；
    ///   ② 进程所在会话号 == 活动控制台会话号，且该会话里有 explorer、没有 LogonUI（没有登录/锁屏界面）。
    /// 反过来，"前台桌面也是 Winlogon + 有 LogonUI（或没有 explorer）"才是真的安全桌面。
    /// </summary>
    private static string DiagnoseSecure(string rawName)
    {
        string fgDesktop = ForegroundDesktopName(out uint fgPid);
        string winsta = WindowStationName();
        uint mySession = OurSessionId();
        uint console = WTSGetActiveConsoleSessionId();
        bool explorer = HasProcess("explorer");
        bool logonUi = HasProcess("LogonUI");

        string basis = $"OpenInputDesktop=「{rawName}」｜窗口站={winsta}｜本进程会话={mySession}（活动控制台={console}）"
                       + $"｜前台窗口所在桌面={fgDesktop}（fgPid={fgPid}）｜explorer={(explorer ? "是" : "否")}"
                       + $"｜LogonUI={(logonUi ? "是" : "否")}";

        if (string.Equals(fgDesktop, "Default", StringComparison.OrdinalIgnoreCase))
        {
            return "MISJUDGE 前台窗口就在 Default 桌面上（用户能点的东西在普通桌面），" + basis;
        }

        if (mySession == console && explorer && !logonUi)
        {
            return "MISJUDGE 会话 " + mySession + " 是活动控制台、explorer 在跑且没有 LogonUI（没有登录/锁屏界面），" + basis;
        }

        // ③ 登录过渡窗口：2026-12-18 22:31:06–09 连续 6 条"确认安全桌面"，同一行里
        // explorer=是 且 LogonUI=是 同时成立 —— 那是登录动画/首屏接管的那一刻，
        // 桌面壳已经起来了、LogonUI 还没退，既不是长期安全桌面，也不该把整条管线切 GDI。
        // 判据：两块进程都在场，但前台窗口不在 Winlogon 上（真锁屏/UAC 时前台一定在 Winlogon）。
        if (explorer && logonUi && !string.Equals(fgDesktop, "Winlogon", StringComparison.OrdinalIgnoreCase))
        {
            return "MISJUDGE 登录过渡窗口（explorer 与 LogonUI 同时在场，前台不在 Winlogon），" + basis;
        }

        return basis;
    }

    private static uint OurSessionId()
    {
        try
        {
            return ProcessIdToSessionId((uint)Environment.ProcessId, out uint sid) ? sid : 0xFFFFFFFF;
        }
        catch
        {
            return 0xFFFFFFFF;
        }
    }

    private static string WindowStationName()
    {
        try
        {
            IntPtr ws = GetProcessWindowStation();
            if (ws == IntPtr.Zero) return "?";
            var sb = new StringBuilder(256);
            return GetUserObjectInformationW(ws, UOI_NAME, sb, sb.Capacity * 2, out _) ? sb.ToString() : "?";
        }
        catch
        {
            return "?";
        }
    }

    /// <summary>前台窗口所在线程绑定的桌面名（排障/自纠用；没有前台窗口时返回 "-"）。</summary>
    private static string ForegroundDesktopName(out uint pid)
    {
        pid = 0;
        try
        {
            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return "-";
            uint tid = GetWindowThreadProcessId(fg, out pid);
            if (tid == 0) return "-";
            IntPtr h = GetThreadDesktop(tid);
            if (h == IntPtr.Zero) return "-";
            return NameOf(h);
        }
        catch
        {
            return "-";
        }
    }

    private static bool HasProcess(string name)
    {
        try
        {
            var ps = System.Diagnostics.Process.GetProcessesByName(name);
            bool any = ps.Length > 0;
            foreach (var p in ps) p.Dispose();
            return any;
        }
        catch
        {
            return false;
        }
    }

    private static void SetState(IntPtr handle, string name)
    {
        lock (Gate)
        {
            // 名字没变：本次新开的句柄直接放掉。
            // 开机第一次轮询就是这种情况（本来就是 Default），不需要句柄也不需要日志。
            if (_name == name)
            {
                if (handle != IntPtr.Zero) CloseDesktop(handle);
                return;
            }

            IntPtr old = _handle;
            _handle = handle;
            _name = name;
            Interlocked.Increment(ref _version);

            // 旧桌面句柄不再作为"当前"使用；已绑定的线程各自持有引用，关掉也不会崩。
            if (old != IntPtr.Zero && old != handle) CloseDesktop(old);

            Log.Ok(name == Unknown
                ? "输入桌面：无法访问（前台是安全桌面，但本进程没有 SYSTEM 权限）"
                : name == "Default"
                    ? "输入桌面：Default（普通桌面）"
                    : $"输入桌面切换为「{name}」（安全桌面，抓屏走 GDI，注入需 SYSTEM 权限）"
                      + $"｜依据：windowSta={WindowStationName()} session={OurSessionId()} console={WTSGetActiveConsoleSessionId()}"
                      + $" fgDesktop={ForegroundDesktopName(out _)}");
        }
    }

    private static string NameOf(IntPtr handle)
    {
        var sb = new StringBuilder(256);
        if (GetUserObjectInformationW(handle, UOI_NAME, sb, sb.Capacity * 2, out _))
        {
            string name = sb.ToString();
            return string.IsNullOrWhiteSpace(name) ? Unknown : name;
        }

        return Unknown;
    }

    /// <summary>
    /// 把当前线程绑到"当前输入桌面"。每个线程各绑一次即可（内部用 ThreadStatic 记住）。
    /// 抓屏线程与注入线程都必须调——桌面是线程属性，不是进程属性。
    /// </summary>
    public static void Ensure()
    {
        // 2026-12-11 停用：这条路径是"UAC 之后键鼠永久失灵"的根因，已由实测锁定。
        //
        // 只要本进程里有任何线程被 SetThreadDesktop 绑到 Winlogon，整个进程的鼠标键盘注入
        // 就废了：UAC 结束、桌面回到 Default、线程名也报 Default，但 mouse_event 一律返回
        // 5（拒绝访问），连续失败到几十上百次，只有重启 worker 才恢复。
        // agent.log 里的证据：14:24:23 成功 → 14:24:35 UAC（抓屏线程 GDI 绑 Winlogon）
        // → 14:25 起 87 次连续被拒，期间前台是 explorer（普通权限），与 UIPI 无关。
        //
        // 结论：默认桌面的线程天生就在 Default 上，根本不需要"切"；安全桌面的活交给
        // 独立的子进程去做，主进程永远不碰 SetThreadDesktop。
        return;
    }

    private static void EnsureLegacy()
    {
        IntPtr handle = _handle;
        if (handle == IntPtr.Zero) return;

        // 只比句柄值是不够的：句柄会被系统回收复用，句柄相同不代表线程真的在目标桌面上；
        // 也不能因为"上次绑过"就不再检查——UAC/锁屏切走再切回来时，线程会被留在旧桌面上，
        // 表现就是"键盘鼠标全都没反应"，而注入调用本身照样返回成功。
        if (_bound == handle && string.Equals(ThreadName(), _name, StringComparison.OrdinalIgnoreCase)) return;

        if (SetThreadDesktop(handle))
        {
            _bound = handle;
        }
        else
        {
            int err = Marshal.GetLastWin32Error();
            _bound = IntPtr.Zero;

            // 以前这里是 Debug，正常日志里根本看不见，线上就只能靠猜。改成限频 Warn。
            long now = Environment.TickCount64;
            if (now - _lastBindFailLog >= 5000)
            {
                _lastBindFailLog = now;
                Log.Warn($"切桌面失败：想绑到「{_name}」，线程当前在「{ThreadName()}」，错误 {err}");
            }
        }
    }

    /// <summary>本线程当前实际所在的桌面名（排障用）。</summary>
    public static string ThreadName()
    {
        try
        {
            IntPtr h = GetThreadDesktop(GetCurrentThreadId());
            if (h == IntPtr.Zero) return Unknown;
            return NameOf(h);
        }
        catch
        {
            return Unknown;
        }
    }

    /// <summary>丢掉"已绑定"的记忆，强制下一次 Ensure() 重新绑一次。</summary>
    public static void ResetBinding()
    {
        _bound = IntPtr.Zero;
    }

    /// <summary>当前输入桌面的句柄（没拿到时为 IntPtr.Zero）。安全桌面专用线程用它把自己绑到那块桌面上。</summary>
    public static IntPtr TryGetHandle()
    {
        lock (Gate)
        {
            return _handle;
        }
    }

    private static bool IsElevated()
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            return new System.Security.Principal.WindowsPrincipal(identity)
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }
}
