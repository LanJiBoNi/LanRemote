using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;
using LanRemote.Client.Audio;
using LanRemote.Client.Diag;
using LanRemote.Shared.Diag;
using LanRemote.Client.Net;
using LanRemote.Client.Ui;
using LanRemote.Shared;
using LanRemote.Shared.Input;
using LanRemote.Shared.Net;
using LanRemote.Shared.Video;
using RButton = LanRemote.Shared.MouseButton;
using RAction = LanRemote.Shared.MouseAction;
using WpfMouseButton = System.Windows.Input.MouseButton;

namespace LanRemote.Client;

public sealed partial class MainWindow
{
    // ─────────────────────── 低级键盘钩子（真正决定"有没有反应"的一段） ───────────────────────

    /// <summary>
    /// 之前只用 WPF 的 PreviewKeyDown 转发按键，只要命中下面任一情况就整条链路静默失效：
    /// ① 窗口不是前台（切了一下别的窗口再点画面）；② 键盘焦点落在本机 TextBox 上（连上后先点地址栏/连接码）；
    /// ③ 本机开着中文输入法，按键被 IME 变成 VK_PROCESSKEY(0xE5)，MapVirtualKey 映射不出扫描码；
    /// ④ 按键被 WPF 的路由事件在某个子控件里 Mark handled。
    /// 现在改成装 WH_KEYBOARD_LL：拿到的是物理键的 vkCode/scanCode，完全绕开焦点与输入法，
    /// 只要「本窗口是前台 + 不在本机输入框里打字」就转发给被控端。
    /// </summary>
    private void InstallKeyboardHook()
    {
        try
        {
            _myHwnd = CurrentRootHwnd();
            if (_kbHook != IntPtr.Zero) return;

            _kbProc = KeyboardHookProc;
            _kbHook = SetWindowsHookEx(13 /*WH_KEYBOARD_LL*/, _kbProc, GetModuleHandle(null), 0);
            KbTrace($"install hook={_kbHook} err={Marshal.GetLastWin32Error()} hwnd={_myHwnd.ToInt64()} pid={Environment.ProcessId}");
            Log.Info($"[输入] 键盘钩子已装 hook=0x{_kbHook.ToInt64():X} 本窗口根句柄=0x{CurrentRootHwnd():X} pid={Environment.ProcessId}"
                     + "（句柄只用于显示，判定每次都实时重取）");
            if (_kbHook == IntPtr.Zero)
                System.Diagnostics.Debug.WriteLine($"键盘钩子安装失败：{Marshal.GetLastWin32Error()}");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("键盘钩子安装异常：" + ex.Message);
        }
    }

    /// <summary>
    /// 实时取"本窗口的顶层根句柄"。**绝不缓存**。
    ///
    /// 2026-12-18 现场（键盘 后台(3736312,681…)，3736312 按键只转发出去 681 次）：
    /// 老代码在 InstallKeyboardHook 里把 WindowInteropHelper(this).Handle 存进 _myHwnd，
    /// 之后只拿 GetForegroundWindow() != _myHwnd 做判据。改显示拓扑/全屏/分辨率会重建 HwndSource，
    /// 缓存下来的句柄当场作废，于是每个按键都被判"不在前台"，键盘全哑；鼠标走的是同一套
    /// "本窗口在前面吗"的心理预期，用户看到的就是键鼠一起失灵。
    /// 现在改成：每次事件实时取句柄 → GetAncestor(GA_ROOT) 折成根窗口 → 只做"同一个进程"比较。
    /// </summary>
    private IntPtr CurrentRootHwnd()
    {
        try
        {
            IntPtr h = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (h == IntPtr.Zero) return IntPtr.Zero;
            IntPtr root = GetAncestor(h, 2 /*GA_ROOT*/);
            return root != IntPtr.Zero ? root : h;
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    /// <summary>
    /// 本窗口现在是不是"前面那个窗口"。三条口径，全部实时取值，缓存句柄不参与判断：
    /// ① 前台句柄属主是本进程 → 前台（全屏/浮层/子窗口都属于我们自己这棵树）；
    /// ② 前台句柄查不到属主（刚销毁/系统正在切换）→ 按前台处理：宁可多发一次，也不让键鼠永久失灵；
    /// ③ 其余（前台是别的程序）→ 后台，原样放行给本机，不影响用户在本机别的窗口里打字。
    /// detail 里带上 fg/my 两个句柄与属主 pid —— 这就是"一眼看出判定用的是哪个句柄"的那条字。
    /// </summary>
    private bool IsOwnWindowForeground(IntPtr mine, out string detail)
    {
        IntPtr fg = GetForegroundWindow();
        uint fgPid = 0;
        if (fg != IntPtr.Zero) GetWindowThreadProcessId(fg, out fgPid);
        uint myPid = (uint)Environment.ProcessId;

        string who = $"fg=0x{fg.ToInt64():X} my=0x{mine.ToInt64():X} myPid={myPid} fgPid={fgPid}";

        if (mine == IntPtr.Zero) { detail = $"本窗口句柄无效 {who}"; return false; }
        if (fg == IntPtr.Zero) { detail = $"无前台窗口(按前台处理) {who}"; return true; }
        if (fgPid == myPid) { detail = $"前台属于本进程 {who}"; return true; }
        if (fgPid == 0) { detail = $"前台句柄无属主(已销毁,按前台处理) {who}"; return true; }

        detail = $"前台是别的程序 fgPid={fgPid} {who}";
        return false;
    }

    /// <summary>前台判定的现场日志：状态一变立刻写，稳定期每 5 秒一条，方便事后一眼看出"当时比的是哪个句柄"。</summary>
    private void LogForegroundDecision(string detail, bool foreground)
    {
        long now = Environment.TickCount64;
        bool changed = _kbFgLastForeground != foreground;
        if (!changed && now - _kbFgLastLogTicks < 5000) return;
        _kbFgLastForeground = foreground;
        _kbFgLastLogTicks = now;
        Log.Info($"[输入] 前台判定={(foreground ? "前台→转发键鼠" : "后台→不转发")} {detail}"
                 + $" 已见={_kbSeen} 已转发={_kbForwarded}");
    }

    /// <summary>
    /// 鼠标侧的同一口径核查。鼠标**不**用前台判定拦点击：第一次点进未激活窗口时前台还没切过来，
    /// 拦掉就等于"第一下点击永远丢失"。这里只记录当时比的是哪个句柄，出问题时能和键盘那条日志对照。
    /// </summary>
    private void LogMouseForegroundOnce()
    {
        long now = Environment.TickCount64;
        if (now - _mouseFgLastLogTicks < 5000) return;
        _mouseFgLastLogTicks = now;
        IntPtr mine = CurrentRootHwnd();
        bool fg = IsOwnWindowForeground(mine, out string detail);
        Log.Info($"[鼠标] 点击已转发；前台判定={(fg ? "前台" : "后台(仅记录,不拦点击)")} {detail}");
    }

    private void UninstallKeyboardHook()
    {
        try
        {
            if (_kbHook != IntPtr.Zero) UnhookWindowsHookEx(_kbHook);
        }
        catch { /* 退出路径，忽略 */ }
        finally
        {
            _kbHook = IntPtr.Zero;
            _kbProc = null;
        }
    }

    private IntPtr KeyboardHookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        KbTrace($"hit nCode={nCode} msg=0x{(long)wParam:X4}");
        if (nCode < 0) return CallNextHookEx(_kbHook, nCode, wParam, lParam);

        int msg = unchecked((int)(long)wParam);
        if (msg is not (0x0100 or 0x0101 or 0x0104 or 0x0105))
            return CallNextHookEx(_kbHook, nCode, wParam, lParam);

        KBDLLHOOKSTRUCT info;
        try { info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam); }
        catch { return CallNextHookEx(_kbHook, nCode, wParam, lParam); }

        _kbSeen++;

        // 只在本窗口前台时接管，别影响用户在本机别的程序里打字。
        // 句柄每次实时重取（见 CurrentRootHwnd 注释：缓存句柄在 HwndSource 重建后必错）。
        IntPtr mine = CurrentRootHwnd();
        _myHwnd = mine;                       // 仅供状态栏/日志展示，判定不读这个字段
        bool foreground = IsOwnWindowForeground(mine, out string fgDetail);
        LogForegroundDecision(fgDetail, foreground);
        if (!foreground)
        {
            _kbLastState = $"后台(fg=0x{(GetForegroundWindow()).ToInt64():X},my=0x{mine.ToInt64():X})";
            return CallNextHookEx(_kbHook, nCode, wParam, lParam);
        }

        if (_session is not { IsConnected: true } || _inputReleased)
        {
            _kbLastState = _inputReleased ? "已释放" : "未连接";
            return CallNextHookEx(_kbHook, nCode, wParam, lParam);
        }

        // 本机正在地址栏/连接码/文本直送框里打字：放行给本机
        if (Keyboard.FocusedElement is TextBox or PasswordBox or ComboBox)
        {
            _kbLastState = "本机输入";
            return CallNextHookEx(_kbHook, nCode, wParam, lParam);
        }

        uint vk = info.vkCode & 0xFF;
        bool down = msg is 0x0100 or 0x0104;

        // 修饰键状态自己记：安全快捷键在本机判定，不能再依赖 RegisterHotKey（键被拦下后系统热键不会触发）。
        // 低级钩子上报左右专属码，投递层才是通用码，两组都认（归类规则在 Shared，可单测）。
        if (HotkeyModifiers.IsCtrl(vk)) _hkCtrl = down;
        else if (HotkeyModifiers.IsShift(vk)) _hkShift = down;
        else if (HotkeyModifiers.IsAlt(vk)) _hkAlt = down;

        // 中文输入法的合成键（VK_PROCESSKEY）拿不到真实键，交给本机的输入法，别乱映射
        if (vk is 0xE5 or 0xFF or 0x00)
            return CallNextHookEx(_kbHook, nCode, wParam, lParam);

        // 本机自己的按键：F11 全屏、全屏下 Esc 退出、安全快捷键。都不往远端发，也不让本机再处理
        if (vk == 0x7A)
        {
            if (down) ToggleFullscreen();
            _kbLastState = "本机全屏";
            return (IntPtr)1;
        }

        if (vk == 0x1B && _fullscreen)
        {
            if (down) ToggleFullscreen();
            _kbLastState = "退出全屏";
            return (IntPtr)1;
        }

        if (down && MatchesPanicHotkey(vk))
        {
            _kbLastState = "安全快捷键";
            ToggleInputRelease();
            return (IntPtr)1;
        }

        int scanCode = (int)(info.scanCode & 0xFF);
        bool extended = (info.flags & 0x01) != 0;

        // 极少数按键（含合成的 keybd_event）扫不到扫描码，用 vk 反查一次兜底
        if (scanCode == 0)
        {
            uint mapped = MapVirtualKeyW(vk, 0);
            scanCode = (int)(mapped & 0xFF);
            if (((mapped >> 8) & 0xFF) == 0xE0) extended = true;
        }

        if (scanCode == 0)
        {
            _kbLastState = $"无扫描码 {vk:X2}";
            return CallNextHookEx(_kbHook, nCode, wParam, lParam);
        }

        _session.SendKey(new KeyEvent { Down = down, ScanCode = scanCode, Extended = extended });
        _kbForwarded++;
        _kbLastState = down ? $"前台0x{mine.ToInt64():X}·转发 {vk:X2}" : $"前台0x{mine.ToInt64():X}·转发";

        // 记下"远端此刻按着哪些键"。窗口一切走、或者会话一断，就照这个表逐个补 key-up，
        // 否则远端会留着一个幽灵 Alt/Ctrl/Space（用户看到的是"没按却一直长按"）。
        if (down) _fwdKeys[KeyIdOf(scanCode, extended)] = (scanCode, extended);
        else _fwdKeys.Remove(KeyIdOf(scanCode, extended));

        // 全部吞掉：本机不再看到这些键。
        // 少了这一步，Ctrl+Esc / Win+X / Alt+Tab 之类会被本机系统接走（开始菜单、任务视图抢前台），
        // 后面再打字就全进本机了 —— 这正是"点了画面打字没反应"的另一半原因。
        return (IntPtr)1;
    }

    /// <summary>当前按下的修饰键是否正好等于安全快捷键预设。</summary>
    private bool MatchesPanicHotkey(uint vk)
    {
        if (_panicSwitch.IsChecked != true) return false;
        if (_hotkeyIndex < 0 || _hotkeyIndex >= HotkeyPresets.Length) return false;

        var preset = HotkeyPresets[_hotkeyIndex];
        if (vk != preset.VirtualKey) return false;

        bool needAlt = (preset.Modifiers & 0x1) != 0;
        bool needCtrl = (preset.Modifiers & 0x2) != 0;
        bool needShift = (preset.Modifiers & 0x4) != 0;

        return needCtrl == _hkCtrl && needAlt == _hkAlt && needShift == _hkShift;
    }

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F11)
        {
            ToggleFullscreen();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape && _fullscreen)
        {
            ToggleFullscreen();
            e.Handled = true;
            return;
        }

        // 钩子在工作时按键已经由钩子转发，这里再发一次就是双发（远端会看到重复字符）
        if (_kbHook != IntPtr.Zero) return;

        if (!RemoteKeyboardActive()) return;

        var mapped = MapKey(e, down: true);
        if (mapped.HasValue)
        {
            _session?.SendKey(mapped.Value);
            e.Handled = true;
        }
    }

    private void OnWindowKeyUp(object sender, KeyEventArgs e)
    {
        if (_kbHook != IntPtr.Zero) return;
        if (!RemoteKeyboardActive()) return;

        var mapped = MapKey(e, down: false);
        if (mapped.HasValue)
        {
            _session?.SendKey(mapped.Value);
            e.Handled = true;
        }
    }
}
