using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LanRemote.Agent.SystemTools;

/// <summary>
/// 被控端的系统级操作：显示器电源、会话锁定、结束进程。
/// 这些都是"远程应急"能力，全部走 Win32，不依赖第三方组件。
/// </summary>
public static class PowerControl
{
    private const int WM_SYSCOMMAND = 0x0112;
    private const int SC_MONITORPOWER = 0xF170;
    private const int MONITOR_ON = -1;
    private const int MONITOR_OFF = 2;

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool LockWorkStation();

    // 关屏期间要让系统"继续跑"：显示器关了不等于电脑能睡。
    // 用 ES_SYSTEM_REQUIRED 只压住系统睡眠，不动显示器，所以屏幕依旧是黑的。
    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);

    private const uint ES_CONTINUOUS = 0x80000000;
    private const uint ES_SYSTEM_REQUIRED = 0x00000002;
    private const uint ES_DISPLAY_REQUIRED = 0x00000001;

    private static readonly IntPtr HWND_BROADCAST = new(0xFFFF);

    private static volatile bool _screenOff;

    /// <summary>当前是不是处于「息屏远控」状态。新会话接管时要据此决定用 GDI 而不是 DXGI。</summary>
    public static bool IsScreenOff => _screenOff;
    private static volatile bool _sessionActive;
    private static Thread? _keepAwakeThread;

    /// <summary>
    /// 会话期间的保活：只要有人在远控，被控机就不许睡、也不许因为空闲把显示器关掉。
    /// 显示器一关，很多机器上 DXGI 抓屏直接停发帧——控制端看到的就是"画面定在壁纸、
    /// 点哪都没反应"，然后连接超时、再也连不上。这正是"点了没反馈"最常见的来源。
    /// 若用户主动开了「息屏远控」，则只压系统睡眠、不点亮屏幕（尊重息屏语义）。
    /// </summary>
    public static void BeginSession()
    {
        _sessionActive = true;
        lock (typeof(PowerControl))
        {
            if (_keepAwakeThread is { IsAlive: true }) return;

            _keepAwakeThread = new Thread(() =>
            {
                while (_sessionActive || _screenOff)
                {
                    try
                    {
                        uint flags = ES_CONTINUOUS | ES_SYSTEM_REQUIRED;
                        if (!_screenOff) flags |= ES_DISPLAY_REQUIRED;
                        SetThreadExecutionState(flags);
                    }
                    catch
                    {
                        // 压不住睡眠也不该影响远控本身
                    }

                    for (int i = 0; i < 15 && (_sessionActive || _screenOff); i++) Thread.Sleep(1000);
                }

                try { SetThreadExecutionState(ES_CONTINUOUS); } catch { }
            })
            {
                IsBackground = true,
                Name = "session-keepawake",
            };

            _keepAwakeThread.Start();
        }
    }

    public static void EndSession() => _sessionActive = false;

    /// <summary>
    /// 息屏远控的语义：**只关显示器，电脑保持正常运行**。
    /// 显示器断电后 Windows 仍会因为"空闲"进睡眠/休眠，那才叫真断线；
    /// 所以关屏期间起一个常驻线程持续声明 ES_SYSTEM_REQUIRED，把系统睡眠压住。
    /// 不声明 ES_DISPLAY_REQUIRED——那会把屏幕点亮，和息屏的目的相反。
    /// </summary>
    public static void SetScreenOff(bool off)
    {
        _screenOff = off;
        if (!off) return;

        lock (typeof(PowerControl))
        {
            if (_keepAwakeThread is { IsAlive: true }) return;

            _keepAwakeThread = new Thread(() =>
            {
                while (_screenOff)
                {
                    try
                    {
                        SetThreadExecutionState(ES_CONTINUOUS | ES_SYSTEM_REQUIRED);
                    }
                    catch
                    {
                        // 压不住睡眠也不该影响远控本身
                    }

                    // 20 秒续一次：即使系统刚唤醒或策略被改，也能很快重新压住
                    for (int i = 0; i < 20 && _screenOff; i++) Thread.Sleep(1000);
                }

                try
                {
                    SetThreadExecutionState(ES_CONTINUOUS);
                }
                catch
                {
                    // 退出路径，忽略
                }
            })
            {
                IsBackground = true,
                Name = "screen-off-keepawake",
            };

            _keepAwakeThread.Start();
        }
    }

    /// <summary>
    /// 关闭显示器——注意是**只关屏**，不是让电脑睡眠/休眠：
    /// 系统、进程、网络、桌面合成都照常运行，配合 <see cref="SetScreenOff"/> 还能压住系统睡眠。
    /// 注意两点：
    /// 1) <c>SendMessage(HWND_BROADCAST)</c> 要等所有顶层窗口处理完才返回，显示器断电时
    ///    某些窗口可能迟迟不响应，会把调用线程卡死几秒甚至更久；这个调用在收包线程上，
    ///    卡住就等于键鼠全断。所以一律丢到后台线程去发，调用方立即返回。
    /// 2) 关的是物理输出，DWM 桌面合成不会停，多数机器上 DXGI Desktop Duplication 仍能抓屏。
    /// </summary>
    public static bool MonitorOff(out string detail) => Request(MONITOR_OFF, "已请求关闭显示器", false, out detail);

    public static bool MonitorOn(out string detail) => Request(MONITOR_ON, "已请求点亮显示器", true, out detail);

    /// <summary>正在后台广播的指令；用来避免"每次输入都重发息屏"时线程越堆越多。</summary>
    private static int _inFlight;

    private static bool Request(int state, string okText, bool force, out string detail)
    {
        try
        {
            if (!force && Interlocked.CompareExchange(ref _inFlight, 1, 0) != 0)
            {
                detail = "上一条显示器指令还在执行";
                return true;
            }

            if (force) Interlocked.Exchange(ref _inFlight, 1);

            var thread = new Thread(() =>
            {
                try
                {
                    SendMessage(HWND_BROADCAST, WM_SYSCOMMAND, (IntPtr)SC_MONITORPOWER, (IntPtr)state);
                }
                catch
                {
                    // 广播失败无所谓，控制端还会再点一次
                }
                finally
                {
                    Interlocked.Exchange(ref _inFlight, 0);
                }
            })
            {
                IsBackground = true,
                Name = "monitor-power"
            };

            thread.Start();
            detail = okText;
            return true;
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _inFlight, 0);
            detail = ex.Message;
            return false;
        }
    }

    public static bool LockSession(out string detail)
    {
        try
        {
            bool ok = LockWorkStation();
            detail = ok ? "已锁定会话" : "锁定被系统拒绝（可能已在锁屏）";
            return ok;
        }
        catch (Exception ex)
        {
            detail = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 强制结束自己的进程。先执行调用方给的清理回调（把我们自己拉起的 ffmpeg 子进程收掉），
    /// 再退出，避免留下孤儿进程继续占着 GPU。
    /// </summary>
    public static void QuitSelf(Action? cleanup, int delayMs = 300)
    {
        Task.Run(async () =>
        {
            await Task.Delay(delayMs);
            try
            {
                cleanup?.Invoke();
            }
            catch
            {
                // 忽略
            }

            Environment.Exit(0);
        });
    }
}