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
using LanRemote.Shared.Net;
using LanRemote.Shared.Video;
using RButton = LanRemote.Shared.MouseButton;
using RAction = LanRemote.Shared.MouseAction;
using WpfMouseButton = System.Windows.Input.MouseButton;

namespace LanRemote.Client;

public sealed partial class MainWindow
{
    // ─────────────────────────── 安全快捷键（防锁死） ───────────────────────────

    /// <summary>取窗口 HWND，首次调用时挂上 WM_HOTKEY 钩子。</summary>
    private void InitHotkey()
    {
        try
        {
            var helper = new System.Windows.Interop.WindowInteropHelper(this);
            IntPtr hwnd = helper.Handle;
            if (hwnd == IntPtr.Zero) return;

            _hwndSource ??= System.Windows.Interop.HwndSource.FromHwnd(hwnd);
            if (_hwndSource != null)
            {
                _hwndSource.RemoveHook(HotkeyHook);
                _hwndSource.AddHook(HotkeyHook);
            }

            RegisterRawMouse(hwnd);

            RefreshHotkey();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("热键初始化失败：" + ex.Message);
            // 热键不可用不影响其它功能，用「立即释放输入」按钮兜底
        }
    }

    private IntPtr HotkeyHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_HOTKEY = 0x0312;
        const int WM_NCHITTEST = 0x0084;
        const int WM_GETMINMAXINFO = 0x0024;
        const int WM_INPUT = 0x00FF;
        const int HTCAPTION = 2;

        if (msg == WM_INPUT)
        {
            // WM_INPUT 的 HRAWINPUT 句柄在 lParam（wParam 只是 RIM_INPUT/RIM_INPUTSINK 输入代码）；
            // 句柄传错会让 GetRawInputData 取不到数据，相对鼠标 Raw Input 增量全部丢失。
            OnRawMouse(lParam);
            return IntPtr.Zero;   // 不吞掉，让系统照常处理（否则会影响本地光标）
        }

        if (msg == WM_GETMINMAXINFO)
        {
            // 无边框窗口默认会按“带 8px 边框”算最大化区域，
            // 结果最大化后四面各溢出屏幕 8px、盖住任务栏。这里按显示器工作区纠正。
            ApplyMaximizedBounds(lParam);
            return IntPtr.Zero;
        }

        if (msg == WM_NCHITTEST)
        {
            // 顶栏空白处交给系统当标题栏处理：按住即可拖动窗口，
            // 拖到屏幕边缘自动吸附（Aero Snap），双击最大化/还原，
            // Win+方向键的贴边平铺也一并由系统接管。
            if (IsInCaptionArea(hwnd, lParam))
            {
                handled = true;
                return new IntPtr(HTCAPTION);
            }

            return IntPtr.Zero;
        }

        if (msg == WM_HOTKEY && wParam.ToInt32() == HotkeyId)
        {
            ToggleInputRelease();
            handled = true;
        }

        return IntPtr.Zero;
    }

    private void ApplyMaximizedBounds(IntPtr lParam)
    {
        try
        {
            IntPtr hwnd = _hwndSource?.Handle ?? new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            var monitor = MonitorFromWindow(hwnd, 2); // MONITOR_DEFAULTTONEAREST
            if (monitor == IntPtr.Zero) return;

            var monitorInfo = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(monitor, ref monitorInfo)) return;

            var info = Marshal.PtrToStructure<MINMAXINFO>(lParam);
            var work = monitorInfo.rcWork;
            var screen = monitorInfo.rcMonitor;

            // F11 真·全屏：铺满整个显示器（连任务栏一起盖住）；
            // 普通最大化：只占工作区，任务栏留着。
            var area = _fullscreen ? screen : work;
            info.ptMaxPosition.X = area.Left - screen.Left;
            info.ptMaxPosition.Y = area.Top - screen.Top;
            info.ptMaxSize.X = area.Right - area.Left;
            info.ptMaxSize.Y = area.Bottom - area.Top;
            Marshal.StructureToPtr(info, lParam, false);
        }
        catch
        {
            // 失败就走系统默认行为
        }
    }

    /// <summary>命中测试：该屏幕点是否落在顶栏的空白（非交互控件）区域。</summary>
    private bool IsInCaptionArea(IntPtr hwnd, IntPtr lParam)
    {
        var topBar = _topBar;
        if (topBar == null || !topBar.IsVisible || _fullscreen) return false;

        long lp = lParam.ToInt64();
        int screenX = (short)(lp & 0xFFFF);
        int screenY = (short)((lp >> 16) & 0xFFFF);

        // 客户区原点（物理像素），再按当前 DPI 折算成 DIP 交给 WPF 做命中测试
        var origin = new POINT { X = 0, Y = 0 };
        if (!ClientToScreen(hwnd, ref origin)) return false;

        var dpi = VisualTreeHelper.GetDpi(this);
        double x = (screenX - origin.X) / dpi.DpiScaleX;
        double y = (screenY - origin.Y) / dpi.DpiScaleY;

        if (x < 0 || y < 0 || x > topBar.ActualWidth || y > topBar.ActualHeight) return false;

        // 顶栏里的按钮/输入框/下拉框必须保留正常点击，不能变成拖窗口
        var hit = topBar.InputHitTest(new Point(x, y)) as DependencyObject;
        while (hit != null && !ReferenceEquals(hit, topBar))
        {
            if (hit is System.Windows.Controls.Primitives.ButtonBase
                or System.Windows.Controls.Primitives.TextBoxBase
                or ComboBox
                or PasswordBox
                or ScrollBar)
                return false;

            hit = hit is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(hit)
                : LogicalTreeHelper.GetParent(hit);
        }

        return true;
    }

    /// <summary>按当前开关/预设（重新）注册全局热键。开关关掉或注册失败时释放。</summary>
    private void RefreshHotkey()
    {
        ReleaseHotkey();

        if (_panicSwitch.IsChecked != true)
        {
            UpdatePanicHint();
            return;
        }

        if (_panicKeyBox.SelectedIndex >= 0) _hotkeyIndex = _panicKeyBox.SelectedIndex;
        if (_hotkeyIndex < 0 || _hotkeyIndex >= HotkeyPresets.Length) _hotkeyIndex = 0;

        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        var preset = HotkeyPresets[_hotkeyIndex];
        _hotkeyRegistered = RegisterHotKey(hwnd, HotkeyId, preset.Modifiers, preset.VirtualKey);

        if (!_hotkeyRegistered)
        {
            // 常用组合可能被别的软件占了，退一档再试，仍失败就提示换一个
            for (int i = 0; i < HotkeyPresets.Length; i++)
            {
                if (i == _hotkeyIndex) continue;
                var alt = HotkeyPresets[i];
                if (RegisterHotKey(hwnd, HotkeyId, alt.Modifiers, alt.VirtualKey))
                {
                    _hotkeyIndex = i;
                    _suppressHotkeyChange = true;
                    try { _panicKeyBox.SelectedIndex = i; }
                    finally { _suppressHotkeyChange = false; }
                    _hotkeyRegistered = true;
                    ShowToast($"原快捷键被占用，已换成 {alt.Name}");
                    break;
                }
            }
        }

        UpdatePanicHint();
        if (!_hotkeyRegistered && _panicSwitch.IsChecked == true)
        {
            ShowToast("安全快捷键注册失败（可能被占用），请换一个组合");
        }
    }

    private void ReleaseHotkey()
    {
        if (!_hotkeyRegistered) return;

        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero) UnregisterHotKey(hwnd, HotkeyId);
        _hotkeyRegistered = false;
    }

    private void UpdatePanicHint()
    {
        string name = HotkeyPresets[Math.Clamp(_hotkeyIndex, 0, HotkeyPresets.Length - 1)].Name;
        if (name.Contains('（')) name = name[..name.IndexOf('（')];

        // 资源在解析出来的界面树里，不在 Window.Resources，用元素自身向上找
        var muted = _panicHint.TryFindResource("MutedBrush") as Brush ?? Brushes.Gray;
        var green = _panicHint.TryFindResource("GreenBrush") as Brush ?? Brushes.LightGreen;

        if (!_hotkeyRegistered && _panicSwitch.IsChecked != true)
        {
            _panicHint.Text = _inputReleased
                ? "远控输入：已释放到本机（点舞台或「立即释放输入」可回去）"
                : "远控输入：已经接管（安全快捷键已关闭）";
            _panicHint.Foreground = muted;
            return;
        }

        if (!_hotkeyRegistered)
        {
            _panicHint.Text = "安全快捷键没生效（被占用或系统不允许），请换一个组合；下方按钮仍可用";
            _panicHint.Foreground = muted;
            return;
        }

        if (_inputReleased)
        {
            _panicHint.Text = $"远控输入：已释放，本机可正常操作 · 按 {name} 或点舞台可重新锁进去";
            _panicHint.Foreground = green;
        }
        else
        {
            _panicHint.Text = $"远控输入：已经接管 · 按 {name} 随时释放鼠标";
            _panicHint.Foreground = muted;
        }
    }

    /// <summary>
    /// 切换「远控接管 / 释放到本机」。
    /// 释放：放掉鼠标捕获、显示光标、停止转发输入，激活本窗口并发一次 Alt+Tab 切出去；
    /// 再按一次：收回焦点、重新捕获鼠标、恢复转发。
    /// </summary>
    private void ToggleInputRelease()
    {
        if (_inputReleased) LockInput();
        else ReleaseInput();
    }

    private void ReleaseInput()
    {
        if (_inputReleased) return;

        ReleaseRemoteKeys();
        ReleaseButtons();
        _inputReleased = true;
        // 释放输入先解开相对模式的指针锁定，再恢复本机光标，避免指针被留在钉住状态；
        // ShowCursor 配对已在 ExitRelativeLock 内按 _cursorHidden 完成，这里不再重复 +1。
        ExitRelativeLock();
        Mouse.OverrideCursor = null;

        _stage.Focus();
        Activate();
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero) SetForegroundWindow(hwnd);

        // 真正"切出去"：模拟一次 Alt+Tab，把前台交回上一个窗口
        SendAltTab();

        UpdatePanicHint();
        ShowToast("已释放输入：鼠标交还本机（再按一次安全快捷键可重新锁进远控）");
    }

    private void LockInput()
    {
        if (!_inputReleased) return;

        _inputReleased = false;
        Activate();
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero) SetForegroundWindow(hwnd);

        _stage.Focus();
        if (_relativeMouse)
        {
            // 重新锁进远控：ClipCursor 钉住指针 + 按自绘光标规则隐藏系统光标
            EnterRelativeLock();
        }
        else
        {
            ShowCursor(true);
        }

        UpdatePanicHint();
        ShowToast(_relativeMouse ? "已重新锁进远控（相对鼠标）" : "已重新锁进远控");
    }

    private static void SendAltTab()
    {
        const byte VK_MENU = 0x12;
        const byte VK_TAB = 0x09;
        const uint KEYEVENTF_KEYUP = 0x0002;

        keybd_event(VK_MENU, 0, 0, UIntPtr.Zero);
        keybd_event(VK_TAB, 0, 0, UIntPtr.Zero);
        keybd_event(VK_TAB, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
        keybd_event(VK_MENU, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
    }

    /// <summary>
    /// 标题栏与窗口边框跟随界面配色。
    /// 只设 20（沉浸式深色）不够：Win11 开了“标题栏显示强调色”时依然是系统亮蓝，
    /// 所以逐条把标题背景/文字/边框色换成设计稿的深色，并开启圆角。
    /// </summary>
    private void ApplyDarkTitleBar()
    {
        try
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            int enabled = 1;
            // 20 = DWMWA_USE_IMMERSIVE_DARK_MODE（Win10 20H1+），19 = Win10 1809~1909
            if (DwmSetWindowAttribute(hwnd, 20, ref enabled, sizeof(int)) != 0)
            {
                DwmSetWindowAttribute(hwnd, 19, ref enabled, sizeof(int));
            }

            // 33 = DWMWA_WINDOW_CORNER_PREFERENCE，2 = DWMWCP_ROUND
            int round = 2;
            DwmSetWindowAttribute(hwnd, 33, ref round, sizeof(int));

            // 35 = DWMWA_CAPTION_COLOR，36 = DWMWA_TEXT_COLOR，34 = DWMWA_BORDER_COLOR
            // 都是 COLORREF（0x00BBGGRR），不是 #RRGGBB
            int caption = Rgb(0x11, 0x16, 0x20);
            int border = Rgb(0x23, 0x2B, 0x38);
            int text = Rgb(0xE9, 0xEE, 0xF7);
            DwmSetWindowAttribute(hwnd, 35, ref caption, sizeof(int));
            DwmSetWindowAttribute(hwnd, 34, ref border, sizeof(int));
            DwmSetWindowAttribute(hwnd, 36, ref text, sizeof(int));
        }
        catch
        {
            // 老系统不支持就算了，不影响功能
        }
    }
}
