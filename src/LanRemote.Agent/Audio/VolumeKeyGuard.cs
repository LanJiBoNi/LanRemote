using System.Runtime.InteropServices;

namespace LanRemote.Agent.Audio;

/// <summary>
/// 静音锁期间吞掉本机键盘的音量键（VK_VOLUME_UP / DOWN / MUTE）。
///
/// Windows 的行为是：系统静音时按一下"音量+"会先取消静音、恢复音量再出声；
/// 即使静音锁能在几毫秒后把静音按回去，音量很大时也会漏出极短的一段。
/// 上锁期间在低级键盘钩子里把这三个键直接按住不转发，系统就不会走到"取消静音"那一步；
/// 解锁后立即卸载钩子，音量键恢复正常。音量面板里的鼠标拖动不归键盘钩子管，
/// 那条路径仍由 MuteLatch 的事件回调 + 主音量压 0 兜底。
/// </summary>
internal static class VolumeKeyGuard
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;
    private const uint WM_QUIT = 0x0012;
    private const uint VK_VOLUME_MUTE = 0xAD;
    private const uint VK_VOLUME_DOWN = 0xAE;
    private const uint VK_VOLUME_UP = 0xAF;

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KbdLlHookStruct
    {
        public uint VkCode;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public IntPtr Hwnd;
        public uint Message;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public int PtX;
        public int PtY;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetMessage(out Msg lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    private static readonly LowLevelKeyboardProc HookCallback = HookProc;
    private static readonly object Gate = new();
    private static Thread? _thread;
    private static uint _threadId;
    private static IntPtr _hook;
    private static bool _wanted;
    private static string _lastError = string.Empty;

    public static bool Active => _hook != IntPtr.Zero;

    /// <summary>安装钩子并保证有一个消息循环线程；已安装时直接返回成功。</summary>
    public static bool Start(out string error)
    {
        error = string.Empty;
        ManualResetEventSlim? ready = null;
        lock (Gate)
        {
            _wanted = true;
            if (_hook != IntPtr.Zero) return true;

            if (_thread == null || !_thread.IsAlive)
            {
                ready = new ManualResetEventSlim(false);
                var gate = ready;
                _thread = new Thread(() => HookThread(gate))
                {
                    IsBackground = true,
                    Name = "volume-key-guard",
                };
                _thread.Start();
            }
        }

        // 必须离开 Gate 再等：钩子线程装好钩子后要拿 Gate 写 _hook/_threadId，
        // 持锁等待会互相卡死到超时（之前正是因此误报 SetWindowsHookEx 失败）。
        ready?.Wait(1500);
        lock (Gate)
        {
            if (_hook != IntPtr.Zero) return true;
            error = _lastError.Length > 0 ? _lastError : "SetWindowsHookEx 超时";
            return false;
        }
    }

    /// <summary>卸载钩子；键盘音量键立即恢复原行为。</summary>
    public static void Stop()
    {
        Thread? thread;
        uint tid;
        lock (Gate)
        {
            _wanted = false;
            thread = _thread;
            tid = _threadId;
            _thread = null;
            _threadId = 0;
        }

        if (tid != 0) PostThreadMessage(tid, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        if (thread != null && thread != Thread.CurrentThread)
        {
            try { thread.Join(500); } catch { /* 忽略 */ }
        }
    }

    private static void HookThread(ManualResetEventSlim ready)
    {
        IntPtr hook = IntPtr.Zero;
        try
        {
            hook = SetWindowsHookEx(WH_KEYBOARD_LL, HookCallback, GetModuleHandle(null), 0);
            if (hook == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                // 单文件/CreateProcessAsUser 场景下 hMod 可能拿不到有效句柄，退一步试 NULL
                hook = SetWindowsHookEx(WH_KEYBOARD_LL, HookCallback, IntPtr.Zero, 0);
                if (hook != IntPtr.Zero) err = 0;
                if (hook == IntPtr.Zero)
                {
                    int err2 = Marshal.GetLastWin32Error();
                    lock (Gate) _lastError = $"SetWindowsHookEx 失败（err={err}/fallback={err2}）";
                }
            }

            lock (Gate)
            {
                _hook = hook;
                _threadId = hook != IntPtr.Zero ? GetCurrentThreadId() : 0;
            }

            ready.Set();

            if (hook != IntPtr.Zero)
            {
                while (_wanted && GetMessage(out Msg msg, IntPtr.Zero, 0, 0) > 0)
                {
                    // 低级键盘钩子不需要 DispatchMessage，消息循环只负责让钩子回调有线程归属
                }
            }
        }
        finally
        {
            if (hook != IntPtr.Zero)
            {
                try { UnhookWindowsHookEx(hook); } catch { /* 忽略 */ }
            }

            lock (Gate)
            {
                _hook = IntPtr.Zero;
                _threadId = 0;
            }
        }
    }

    private static IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            int msg = wParam.ToInt32();
            if (msg == WM_KEYDOWN || msg == WM_KEYUP || msg == WM_SYSKEYDOWN || msg == WM_SYSKEYUP)
            {
                uint vk = (uint)Marshal.ReadInt32(lParam);
                if (vk == VK_VOLUME_UP || vk == VK_VOLUME_DOWN || vk == VK_VOLUME_MUTE)
                {
                    // 吞掉：不调用 CallNextHookEx，系统收不到音量键，也就不会取消静音
                    return (IntPtr)1;
                }
            }
        }

        return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }
}